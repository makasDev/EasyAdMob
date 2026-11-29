using UnityEngine;
using System;
using System.Collections;

#if EASY_ADMOB_GOOGLE_MOBILE_ADS
using GoogleMobileAds.Api;
using GoogleMobileAds.Ump.Api;
#endif

namespace EasyAdMob
{
    /// <summary>
    /// Singleton entry point for every ad in the game (banner, interstitial, rewarded,
    /// rewarded interstitial).
    ///
    /// The class is split in two halves on purpose:
    ///
    ///  - AdManager itself owns everything that is not platform specific: the public
    ///    API, the static events, the per-format load toggles, the exponential-backoff
    ///    retry scheduler, the UMP consent gate, and the PlayerPrefs marker that keeps a
    ///    rewarded-ad reward from being lost if the app is killed mid-ad.
    ///
    ///  - Everything that touches the Google Mobile Ads SDK lives in one of the
    ///    <see cref="AdPlatform"/> implementations at the bottom of this file, each of
    ///    which is compiled only for the configuration it belongs to. That way the
    ///    retry/consent/reward bookkeeping is written exactly once instead of being
    ///    duplicated behind #if inside every Show...Ad method.
    ///
    /// There are three implementations: GoogleMobileAdsAdPlatform (real device builds),
    /// SimulatedAdPlatform (the Editor, where the SDK's Android half is Editor-disabled
    /// so no real call could succeed), and UnavailableAdPlatform (no SDK and no define).
    ///
    /// Ad units are configured as a per-format waterfall. Every format owns an ordered
    /// chain of ad unit ids and a load walks it from the top, only moving on to the
    /// next id when the one it is on fails to load - so the best-paying unit is offered
    /// first and the ones underneath it keep the fill rate up. Each of the four formats
    /// has that chain behind its own use...Waterfall toggle, which is OFF by default, so
    /// an existing project keeps resolving its single ...AdUnitId exactly as it always
    /// did until its owner deliberately opts that format in. The chain bookkeeping that
    /// walks a format is written once, generically, for all four.
    ///
    /// It also implements ISerializationCallbackReceiver, which is what heals projects
    /// that were set up before those waterfalls existed: their scenes still store the
    /// old single-string unit ids, and the callbacks near the serialized fields promote
    /// each one into its own format's chain on load.
    /// </summary>
    public class AdManager : MonoBehaviour, ISerializationCallbackReceiver
    {
        public static AdManager Instance { get; private set; }

        public static event Action OnBannerAdLoaded;
        public static event Action OnInterstitialAdLoaded;
        public static event Action OnRewardedAdLoaded;
        public static event Action OnRewardedInterstitialAdLoaded;

        // Fired whenever any fullscreen ad (rewarded, interstitial, rewarded
        // interstitial) opens or closes — e.g. so games can pause and resume
        // background music while the ad is on screen.
        public static event Action OnAdOpening;
        public static event Action OnAdClosed;

        // Raised at most once per launch, during Start, BEFORE any ad load is issued,
        // when the previous session earned a rewarded-ad reward but was killed before
        // the ad's close handler could settle it (the app went away while the ad was
        // still on screen). The reward is not lost - the format that earned it is
        // parked in PlayerPrefs under PendingRewardKey, and this event tells the game
        // "the player is still owed one". Subscribe here to pay it out again; see
        // HandleRewardEarned for the write and HandleAdClosed for the clear.
        public static event Action OnPendingRewardRecovered;

        // Google's TEST unit ids - the same defaults every unit-id field in this file
        // uses, and what each waterfall below is initialized to. The migration in
        // OnAfterDeserialize has to recognize them, one per format: a scene saved before
        // that format's waterfall existed deserializes with the array still holding this
        // untouched default (Unity runs the field initializer and only then applies the
        // keys that are actually present in the file), which is exactly the "nothing has
        // been configured in the chain yet" state the legacy string gets promoted into.
        private const string BannerWaterfallDefaultUnitId = "ca-app-pub-3940256099942544/6300978111";
        private const string InterstitialWaterfallDefaultUnitId = "ca-app-pub-3940256099942544/1033173712";
        private const string RewardedWaterfallDefaultUnitId = "ca-app-pub-3940256099942544/5224354917";
        private const string RewardedInterstitialWaterfallDefaultUnitId = "ca-app-pub-3940256099942544/5354046379";

        [Header("Banner Settings")]
        [SerializeField] private string bannerAdUnitId = "ca-app-pub-3940256099942544/6300978111"; // Default Test ID
#if EASY_ADMOB_GOOGLE_MOBILE_ADS
        [SerializeField] private AdPosition bannerPosition = AdPosition.Bottom;
#endif
        [SerializeField] private bool loadBannerOnStart = false;

        [Header("Banner Ad Units (waterfall)")]
        // Off by default, so an existing project keeps resolving its banner through the
        // single bannerAdUnitId above, exactly as it always did. When ticked, UnitsFor
        // walks bannerAdUnitIds instead - see rewardedAdUnitIds for what the chain means.
        [SerializeField] private bool useBannerWaterfall = false;

        // A plain visible [SerializeField], deliberately NOT [HideInInspector]: the
        // package's AdManagerEditor draws every field manually now and relies on
        // [SerializeField] to find them, so hiding a chain here would silently drop it
        // from the Inspector. Instance initializers cannot seed it from the singular
        // field, which is why it carries the test default as a literal.
        [SerializeField] private string[] bannerAdUnitIds = { BannerWaterfallDefaultUnitId };

        [Header("Interstitial Settings")]
        [SerializeField] private string interstitialAdUnitId = "ca-app-pub-3940256099942544/1033173712"; // Default Test ID
        [SerializeField] private bool loadInterstitialOnStart = false;

        [Header("Interstitial Ad Units (waterfall)")]
        // Same pair as the banner: see useBannerWaterfall and bannerAdUnitIds.
        [SerializeField] private bool useInterstitialWaterfall = false;
        [SerializeField] private string[] interstitialAdUnitIds = { InterstitialWaterfallDefaultUnitId };

        [Header("Rewarded Settings")]
        // The single rewarded ad unit id, resolved whenever useRewardedWaterfall below is
        // off - exactly the pattern banner, interstitial and rewarded interstitial follow,
        // so all four formats behave identically. It is no longer migration-only: it is
        // still what heals a scene saved before the waterfall existed (see
        // OnAfterDeserialize, which promotes it into the chain's first slot exactly once),
        // but with the toggle off it is what UnitsFor resolves and therefore what a load
        // actually asks the SDK for. The field is left serialized under this exact name
        // forever, never deleted, so every future clone of an old scene heals itself the
        // same way on its own first load.
        [SerializeField] private string rewardedAdUnitId = "ca-app-pub-3940256099942544/5224354917"; // Default Test ID

        [Header("Rewarded Ad Units (waterfall)")]
        // Ordered top-to-bottom: the FIRST unit is tried first, and a lower one is only
        // requested when the one above it fails to load. Putting the best-paying unit at
        // the top gives it the first chance at every impression while the units under it
        // keep the fill rate up - a single request walks the chain until something
        // fills, and only a fully exhausted chain falls through to the exponential retry
        // timer (which then retries the whole chain from the top).
        //
        // Every format owns this same pair of fields; only rewarded ships with more than
        // one id configured out of the box, and the other three are one toggle away from
        // exactly the same behaviour.
        [SerializeField] private bool useRewardedWaterfall = false;
        [SerializeField] private string[] rewardedAdUnitIds = { RewardedWaterfallDefaultUnitId };

        [Header("Rewarded Interstitial Settings")]
        [SerializeField] private string rewardedInterstitialAdUnitId = "ca-app-pub-3940256099942544/5354046379"; // Default Test ID
        [SerializeField] private bool loadRewardedInterstitialOnStart = false;

        [Header("Rewarded Interstitial Ad Units (waterfall)")]
        // Same pair as the banner: see useBannerWaterfall and bannerAdUnitIds.
        [SerializeField] private bool useRewardedInterstitialWaterfall = false;
        [SerializeField] private string[] rewardedInterstitialAdUnitIds = { RewardedInterstitialWaterfallDefaultUnitId };

        [Header("Privacy & Consent")]
        // Off by default so existing projects behave exactly as before. When on (and
        // the SDK define is set for a real platform) Start gathers UMP consent before
        // the SDK is initialized and refuses to fire the first request while
        // ConsentInformation.CanRequestAds() is false. Ignored in the Editor, where the
        // flow is simulated and consent is treated as NotRequired.
        [SerializeField] private bool useConsentForm = false;

        [Header("Editor Simulation (ignored on device)")]
        // These three only do anything while EASY_ADMOB_GOOGLE_MOBILE_ADS is defined
        // for the Editor target - see SimulatedAdPlatform. They are always visible in
        // the Inspector so a prefab can carry them between projects, but a device
        // build never reads them.
        [SerializeField] private float simulatedLoadDelay = 0.5f;
        [SerializeField, Range(0f, 1f)] private float simulatedLoadFailureRate = 0f;
        [SerializeField] private float simulatedAdDuration = 2f;

        // ===================== UNIT WATERFALL MIGRATION =====================
        // AdManager used to hold exactly ONE ad unit id per format (bannerAdUnitId,
        // interstitialAdUnitId, rewardedAdUnitId and rewardedInterstitialAdUnitId above).
        // The waterfalls replaced those with ordered chains, and every scene/prefab saved
        // by an older version of this package still stores only the single strings -
        // Unity would otherwise deserialize them with each array left at its field
        // initializer (Google's test id), which would silently point an existing
        // project's ads at the wrong ad unit.
        //
        // These two callbacks heal that the first time such a scene is loaded, by
        // promoting each stored string into its own format's chain. The legacy fields
        // are deliberately NEVER deleted - not from this file, and not from saved scenes:
        // Unity writes them straight back out untouched, so every future clone of an old
        // scene heals itself the same way on its own first load and no manual fix-up
        // pass over existing scenes is ever needed.

        // The legacy single-unit value each format's chain was last promoted from,
        // indexed by AdFormat, recorded so the promotion cannot happen twice for the same
        // write. Without it, an emptied chain would simply be re-filled from the legacy
        // field on every deserialize, undoing a deliberate "no units" choice.
        // [HideInInspector] because AdManagerEditor draws nothing for it: it is pure
        // migration bookkeeping, and a designer has nothing to configure here.
        [HideInInspector]
        [SerializeField] private string[] adUnitMigrationSources = new string[AdFormatCount];

        // Nothing to do here: the migration only ever reads serialized state, and
        // ISerializationCallbackReceiver demands both halves of the pair.
        public void OnBeforeSerialize()
        {
        }

        public void OnAfterDeserialize()
        {
            // All four formats heal the same way, in the same order every time: a scene
            // written before a format's waterfall existed carries that format's singular
            // string and nothing else, and the chain it deserializes into therefore holds
            // only the untouched test-id default - the one state a legacy value is allowed
            // to be promoted into.
            PromoteLegacyUnit(AdFormat.Banner);
            PromoteLegacyUnit(AdFormat.Interstitial);
            PromoteLegacyUnit(AdFormat.Rewarded);
            PromoteLegacyUnit(AdFormat.RewardedInterstitial);
        }

        // Promotes one format's legacy single-unit value into that format's chain, if and
        // only if nothing in the chain is the user's own choice yet. The rewarded path
        // behaved exactly like this before the other three formats grew waterfalls, so it
        // keeps working without change.
        private void PromoteLegacyUnit(AdFormat format)
        {
            string legacyUnit = SingularUnitId(format);

            // Nothing to promote. Either the project was configured after the waterfall
            // existed (empty legacy field), or this exact value was already promoted:
            // promoting it again would only undo whatever the user deliberately did to
            // the chain afterwards - which is also what keeps a chain the user emptied
            // on purpose from being silently re-filled on every deserialize.
            if (string.IsNullOrEmpty(legacyUnit)
                || legacyUnit == MigrationSource(format))
            {
                return;
            }

            // Still on the field initializer's default, i.e. nobody ever put a real unit
            // id in the legacy field - a project that only ever used the waterfall.
            if (legacyUnit == WaterfallDefaultUnitId(format))
            {
                return;
            }

            // Adopt an older promotion instead of repeating it. The version that first
            // promoted a legacy value into the chain recorded no source (per-format
            // records are new here), so on its very first deserialize such a scene looks
            // like a fresh promotion candidate: a chain the user then emptied on purpose
            // would be silently re-filled, which is the one thing the source record exists
            // to prevent. Recording it is enough - the chain is already right - and it
            // leaves the promoted-into-chain behaviour of every existing project exactly
            // as it was.
            if (ChainContains(format, legacyUnit))
            {
                adUnitMigrationSources[(int)format] = legacyUnit;
                return;
            }

            // Only promote into a chain the user has not taken ownership of yet. A chain
            // holding anything other than the untouched default (or the value this
            // migration itself wrote last) is a deliberate configuration, and it wins.
            if (ChainIsUserConfigured(format))
            {
                return;
            }

            SetChain(format, new[] { legacyUnit });
            adUnitMigrationSources[(int)format] = legacyUnit;

            Debug.LogWarning(
                $"[AdManager] Migrated the legacy single {FormatSuffix(format)} ad unit id ('{legacyUnit}') into the '{WaterfallListName(format)}' list as its first unit. The old field is kept in the scene only so future clones heal themselves the same way."
            );
        }

        // True when the chain holds at least one unit the user chose, as opposed to the
        // field initializer's default or the value this migration promoted earlier. An
        // entirely empty (or all null/empty) chain is therefore NOT user configured, and a
        // single-element chain holding that format's untouched test-id default is not
        // either - which is exactly the state a pre-waterfall scene deserializes into, and
        // what still lets such a project be healed.
        private bool ChainIsUserConfigured(AdFormat format)
        {
            string[] chain = ChainFor(format);
            if (chain == null)
            {
                return false;
            }

            string defaultUnitId = WaterfallDefaultUnitId(format);
            string migrationSource = MigrationSource(format);

            foreach (string unit in chain)
            {
                if (string.IsNullOrEmpty(unit)
                    || unit == defaultUnitId
                    || unit == migrationSource)
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        // Whether the legacy value is already sitting in the chain, i.e. an older build
        // promoted it here and this migration only has to take note of that.
        private bool ChainContains(AdFormat format, string unit)
        {
            string[] chain = ChainFor(format);
            if (chain == null)
            {
                return false;
            }

            foreach (string entry in chain)
            {
                if (entry == unit)
                {
                    return true;
                }
            }

            return false;
        }

        // PlayerPrefs key holding the format that earned a reward but was never paid
        // out because the app died while the ad was still on screen. Written inside the
        // SDK's reward callback (so it survives anything that happens next) and deleted
        // once the caller's reward callback has run on close. The game-side consumer
        // only ever needs to know the key and OnPendingRewardRecovered.
        private const string PendingRewardKey = "EasyAdMob.PendingReward";
        private const string PendingRewardRewardedValue = "Rewarded";
        private const string PendingRewardRewardedInterstitialValue = "RewardedInterstitial";

        // Exponential backoff used when a load fails: 2s -> 5s -> 15s -> 60s, then held
        // at 60s for as long as the device keeps failing. Rewound to the first step by
        // every explicit load (startup, the post-show reload, or a manual Load...Ad
        // call) so a fresh request always starts with a 2s retry rather than inheriting
        // whatever the last outage left behind.
        private static readonly float[] RetryBackoffSteps = { 2f, 5f, 15f, 60f };

        // Internal identifier for the four formats. Deliberately private: the public
        // API stays name-based (LoadRewardedAd, ShowBannerAd, ...) exactly as it always
        // was, this only keeps the shared control flow from being four copy-pasted
        // blocks.
        private enum AdFormat { Banner, Interstitial, Rewarded, RewardedInterstitial }

        private const int AdFormatCount = 4;

        // The only seam between this class and the platform-specific SDK calls; see the
        // implementations at the bottom of the file. Never null after Awake.
        private AdPlatform platform;

        // One retry timer per format, plus the backoff step that format is currently
        // on. Because each entry is a single coroutine and ScheduleRetry bails out when
        // one is already pending, a format can never end up with two in-flight retries,
        // however often it fails.
        private readonly Coroutine[] pendingRetryCoroutines = new Coroutine[AdFormatCount];
        private readonly int[] retryBackoffStep = new int[AdFormatCount];

        // One waterfall position per format: the index, inside that format's unit chain
        // (see UnitsFor), of the unit currently being requested. It is advanced by a
        // failed load (falling through to the next unit down the chain, with no backoff
        // delay) and set by every explicit request - normally to 0, so the best-paying unit
        // gets the first shot, but to the last unit that filled when the format remembers
        // one (see lastFilledUnitIndex). Kept as a plain array rather than on the platform
        // because it is control flow, not SDK state.
        private readonly int[] waterfallIndex = new int[AdFormatCount];

        // Which unit of each format's chain actually filled most recently, indexed the
        // same way as waterfallIndex, or -1 when that format has no remembered fill.
        // Read once, by RequestLoad: instead of always rewinding to the top, an explicit
        // request resumes from the unit that last filled, so a chain where unit 1 is dry
        // and unit 2 keeps filling does not spend a request and a few hundred
        // milliseconds re-walking unit 1 on every single reload.
        //
        // The trade-off is honest and deliberate: while a cheaper unit keeps filling, the
        // best-priced one is no longer being chased on every impression - it only gets
        // another shot when the chain is fully exhausted (which clears the index) or when
        // the remembered index stops being a valid position in the chain. A unit that
        // stops filling entirely self-corrects through the normal exhaustion path; a unit
        // that merely gets worse priced does not, until then.
        private readonly int[] lastFilledUnitIndex = new int[AdFormatCount] { -1, -1, -1, -1 };

        // Which in-flight load attempt this format is on, bumped by IssueLoad on every
        // request it issues and carried down to the platform and back on the load
        // callbacks. Loads are asynchronous and a format can have more than one in flight
        // (a second load kicked off while the first is still pending), so without this the
        // SDK would deliver whichever callback lands LAST, not whichever request is
        // NEWEST - an old ad could overwrite a newer one, and one stale failure could
        // advance the waterfall for a request that was already superseded. A callback
        // whose generation is no longer current is dropped by the HandleAd...
        // methods below. Zero is never a valid generation, so it is also the value a
        // format that has never issued a load carries.
        private readonly int[] loadGeneration = new int[AdFormatCount];

        // The fullscreen ad that is currently on screen, if any. Only one can exist at
        // a time (Show consumes the ad object), so a single slot is enough to remember
        // which callbacks this attempt owes the caller - which keeps the reward/close
        // bookkeeping in one place instead of per format.
        private FullscreenShowRequest activeShow;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);

#if EASY_ADMOB_GOOGLE_MOBILE_ADS && UNITY_EDITOR
            // The Android half of the Google Mobile Ads SDK is Editor-disabled, so no
            // real SDK call can succeed in play mode. Everything below still walks the
            // real control flow (consent -> initialize -> load -> show -> reward ->
            // close -> reload -> retry), just against a simulated backend that
            // reproduces the SDK's timing semantics.
            platform = new SimulatedAdPlatform(
                this,
                simulatedLoadDelay,
                simulatedLoadFailureRate,
                simulatedAdDuration);
            Debug.Log("[EasyAdMob] Editor simulation: EASY_ADMOB_GOOGLE_MOBILE_ADS is defined for the Editor target, so ads are SIMULATED - no real Google Mobile Ads API call runs in play mode. Timings come from the 'Editor Simulation' fields on this component.");
#elif EASY_ADMOB_GOOGLE_MOBILE_ADS
            // Only bannerPosition is still passed in: every ad unit id now travels from
            // AdManager to the platform per request (the waterfall picks the id), so the
            // platform no longer owns any of them.
            platform = new GoogleMobileAdsAdPlatform(bannerPosition);
#else
            // No SDK (or the define symbol is off): the public API still exists and
            // still answers callers, it just never has anything to hand over.
            platform = new UnavailableAdPlatform();
#endif

            platform.LoadSucceeded += HandleAdLoaded;
            platform.LoadFailed += HandleAdLoadFailed;
            platform.AdOpened += HandleAdOpened;
            platform.AdClosed += HandleAdClosed;
            platform.RewardEarned += HandleRewardEarned;
            platform.ShowFailed += HandleAdShowFailed;
        }

        private IEnumerator Start()
        {
            // Deliberately the very first thing Start does. A reward earned in a
            // previous session but never paid out has to be surfaced before any ad load
            // is issued - otherwise a startup load could settle and reload underneath
            // the recovery, and the game would have no way to tell whether it still
            // owes the player something.
            RecoverPendingReward();

            if (!platform.IsAvailable)
            {
                Debug.LogWarning("[EasyAdMob] Google Mobile Ads SDK is missing or EASY_ADMOB_GOOGLE_MOBILE_ADS symbol is not defined.");
                yield break;
            }

            // Consent has to be resolved before the SDK initializes: initializing can
            // already put the SDK in a state where it starts making requests, and
            // Google's guidance is to have consent settled by then, not after.
            if (useConsentForm)
            {
                yield return GatherConsent();

                // Never fire a request we are not allowed to fire. Skipping the loads
                // entirely (rather than letting them fail or, worse, succeed) keeps the
                // consent decision honest; the formats simply stay empty until the next
                // launch, by which point consent has been granted.
                if (!CanRequestAds())
                {
                    Debug.LogWarning("[AdManager] ConsentInformation.CanRequestAds() returned false - skipping ad loading instead of firing requests without consent.");
                    yield break;
                }
            }

            yield return platform.Initialize();

            // Every format is loaded only when its own toggle is on, so an unticked
            // format costs nothing at startup and never becomes ready on its own (its
            // Show...Ad then reports back through onAdUnavailable instead - see
            // ReportFormatDisabled). The standard rewarded format has no toggle and has
            // been loaded unconditionally, so it stays that way.
            if (loadBannerOnStart)
            {
                LoadBannerAd();
            }

            if (loadInterstitialOnStart)
            {
                LoadInterstitialAd();
            }

            LoadRewardedAd();

            if (loadRewardedInterstitialOnStart)
            {
                LoadRewardedInterstitialAd();
            }
        }

        // ===================== BANNER ADS =====================

        public void LoadBannerAd()
        {
            RequestLoad(AdFormat.Banner);
        }

        public bool IsBannerAdReady()
        {
            return platform.IsLoaded(AdFormat.Banner);
        }

        // Banner loading is asynchronous (BannerView.LoadAd fires OnBannerAdLoaded/
        // OnBannerAdLoadFailed some time later), so unlike the full-screen ad types this
        // can't bundle a synchronous readiness check the same way - there's nothing to
        // instantly show yet. If no banner is loaded, this starts a load and lets the
        // caller know via onAdUnavailable so they aren't left silently waiting; the banner
        // will still appear once loaded if the caller calls ShowBannerAd() again, or you can
        // subscribe to IsBannerAdReady() polling / your own loaded-state UI as needed.
        //
        // One extra case: if the format is disabled (loadBannerOnStart is off) and
        // nothing has been loaded for it, the call stops dead - no load is kicked off and
        // onAdUnavailable is the only thing that happens. See ReportFormatDisabled.
        //
        // Readiness is checked before the toggle on purpose: a manual LoadBannerAd()
        // preload still wins, so an ad that is loaded is always an ad that can be
        // shown, and the two never disagree.
        public void ShowBannerAd(Action onAdUnavailable = null)
        {
            if (IsBannerAdReady())
            {
                platform.ShowBanner();
                return;
            }

            if (!IsFormatEnabled(AdFormat.Banner))
            {
                ReportFormatDisabled(AdFormat.Banner, onAdUnavailable);
                return;
            }

            Debug.LogWarning("[AdManager] ShowBannerAd called but no banner ad was loaded yet. Loading one now.");
            onAdUnavailable?.Invoke();
            LoadBannerAd();
        }

        public void HideBannerAd()
        {
            platform.HideBanner();
        }

        public void DestroyBannerAd()
        {
            // Destroying also drops any in-flight load for this format, so a destroyed
            // banner can never be resurrected by a callback that was still running.
            CancelPendingRetry(AdFormat.Banner);
            platform.DestroyBanner();
        }

        // ===================== REWARDED ADS (Standard) =====================

        public void LoadRewardedAd()
        {
            RequestLoad(AdFormat.Rewarded);
        }

        public bool IsRewardedAdReady()
        {
            return platform.CanShow(AdFormat.Rewarded);
        }

        // NOTE: onRewardSuccess is now invoked from OnAdFullScreenContentClosed,
        // not from the Show() reward callback. On current GMA versions the reward
        // callback can fire several seconds before the user actually dismisses the
        // ad (taps the X), so any gameplay logic gated on it was running while the
        // ad was still on screen. Gating on close instead makes sure game state
        // only changes once the player is actually back looking at the game.
        //
        // Readiness is checked internally now, so callers don't need to call
        // IsRewardedAdReady() themselves first - IsRewardedAdReady() is still public
        // for anyone who wants to gate UI on it (e.g. disabling a "Watch Ad" button
        // while nothing is loaded). If no ad is available, onAdUnavailable fires
        // instead of onRewardSuccess (silently doing nothing here would leave the
        // caller with no way to know the reward never happened), and a fresh ad
        // load is kicked off in the background either way.
        //
        // The standard rewarded format is the one format with no load...OnStart
        // toggle: it has always been loaded unconditionally at startup, so unlike the
        // other three it has nothing to gate on here.
        public void ShowRewardedAd(Action onRewardSuccess, Action onAdUnavailable = null)
        {
            if (platform.CanShow(AdFormat.Rewarded))
            {
                ShowFullscreen(AdFormat.Rewarded, onRewardSuccess, onAdUnavailable);
            }
            else
            {
                Debug.LogWarning("[AdManager] ShowRewardedAd called but no rewarded ad was ready. Loading one for next time.");
                onAdUnavailable?.Invoke();
                LoadRewardedAd();
            }
        }

        // ===================== REWARDED INTERSTITIAL ADS =====================

        public void LoadRewardedInterstitialAd()
        {
            RequestLoad(AdFormat.RewardedInterstitial);
        }

        public bool IsRewardedInterstitialAdReady()
        {
            return platform.CanShow(AdFormat.RewardedInterstitial);
        }

        // Same fix as ShowRewardedAd: gate onRewardSuccess on OnAdFullScreenContentClosed
        // instead of the Show() reward callback. Also same readiness-bundling as
        // ShowRewardedAd - see its comment for why onAdUnavailable exists.
        public void ShowRewardedInterstitialAd(Action onRewardSuccess, Action onAdUnavailable = null)
        {
            if (platform.CanShow(AdFormat.RewardedInterstitial))
            {
                ShowFullscreen(AdFormat.RewardedInterstitial, onRewardSuccess, onAdUnavailable);
            }
            else if (!IsFormatEnabled(AdFormat.RewardedInterstitial))
            {
                // Deliberately after the readiness check (see ShowBannerAd): a manual
                // LoadRewardedInterstitialAd() preload still gets shown.
                ReportFormatDisabled(AdFormat.RewardedInterstitial, onAdUnavailable);
            }
            else
            {
                Debug.LogWarning("[AdManager] ShowRewardedInterstitialAd called but no ad was ready. Loading one for next time.");
                onAdUnavailable?.Invoke();
                LoadRewardedInterstitialAd();
            }
        }

        public void ShowRewardedInterstitialAd() => ShowRewardedInterstitialAd(null, null);

        // ===================== INTERSTITIAL ADS =====================

        public void LoadInterstitialAd()
        {
            RequestLoad(AdFormat.Interstitial);
        }

        public bool IsInterstitialAdReady()
        {
            return platform.CanShow(AdFormat.Interstitial);
        }

        public void ShowInterstitialAd(Action onAdUnavailable = null)
        {
            if (platform.CanShow(AdFormat.Interstitial))
            {
                ShowFullscreen(AdFormat.Interstitial, null, onAdUnavailable);
            }
            else if (!IsFormatEnabled(AdFormat.Interstitial))
            {
                // See ShowBannerAd for why the readiness check comes first.
                ReportFormatDisabled(AdFormat.Interstitial, onAdUnavailable);
            }
            else
            {
                Debug.LogWarning("[AdManager] ShowInterstitialAd called but no ad was ready. Loading one for next time.");
                onAdUnavailable?.Invoke();
                LoadInterstitialAd();
            }
        }

        // ===================== SHARED SHOW / LOAD PLUMBING =====================
        // Everything below this line is the control flow that used to be duplicated
        // inside each Show...Ad method, now written once and driven by whichever
        // AdPlatform implementation is active. That covers the ad-unit waterfall too:
        // which unit of a format's chain is being tried, when to fall through to the
        // next one, and when to stop and let the backoff retry a whole cycle.

        // Reports back through onAdUnavailable for a format whose load...OnStart toggle is
        // off, and does NOT kick off a load. A disabled format is never loaded at startup,
        // so nothing is (or ever will be) available for it, and loading here would
        // silently resurrect a format the developer deliberately switched off - plus
        // start a retry loop for it. Only reached when nothing is loaded: callers get
        // this instead of a show, which is how they learn nothing is coming.
        private void ReportFormatDisabled(AdFormat format, Action onAdUnavailable)
        {
            Debug.LogWarning(
                $"[AdManager] Show{FormatSuffix(format)} called but 'Load {FormatSuffix(format)} On Start' is off, " +
                $"so {FormatSuffix(format)} ads are never loaded and there is nothing to show. " +
                $"Tick the toggle in the AdManager inspector, or call Load{FormatSuffix(format)}Ad() yourself to preload one."
            );
            onAdUnavailable?.Invoke();
        }

        // Hands the ad to the platform and parks the caller's callbacks so the reward
        // and close handlers know who to pay and who to notify.
        private void ShowFullscreen(AdFormat format, Action onRewardSuccess, Action onAdUnavailable)
        {
            activeShow = new FullscreenShowRequest
            {
                Format = format,
                OnRewardSuccess = onRewardSuccess,
                OnAdUnavailable = onAdUnavailable,
                RewardGranted = false
            };

            platform.ShowFullscreen(format);
        }

        private void HandleAdOpened(AdFormat format)
        {
            Debug.Log($"[AdManager] {FormatSuffix(format)} ad is on screen.");
            OnAdOpening?.Invoke();
        }

        // Fired by the SDK's own reward callback, i.e. while the ad is still on screen
        // and before it closes. The reward itself is deliberately NOT paid out here
        // (see the ShowRewardedAd comment) - what happens instead is bookkeeping that
        // survives the process dying right now: the format that earned it is parked in
        // PlayerPrefs and saved immediately, so the next launch can pay it back out
        // through OnPendingRewardRecovered.
        private void HandleRewardEarned(AdFormat format)
        {
            Debug.Log($"[AdManager] Reward earned from the {FormatSuffix(format)} ad - held until the ad closes.");

            PlayerPrefs.SetString(PendingRewardKey, PendingRewardValue(format));
            PlayerPrefs.Save();

            if (activeShow != null)
            {
                activeShow.RewardGranted = true;
            }
        }

        // Fired when any fullscreen ad closes. This is where the caller's reward is
        // finally paid, and where the pending-reward marker is cleared.
        private void HandleAdClosed(AdFormat format)
        {
            OnAdClosed?.Invoke();

            FullscreenShowRequest request = activeShow;
            activeShow = null;

            if (request != null && request.RewardGranted)
            {
                // Settle the caller first, then clear the marker. Clearing any earlier
                // would lose the reward outright if the app went away mid-callback, and
                // clearing immediately after keeps the double-payment window down to the
                // handful of instructions between the two calls.
                request.OnRewardSuccess?.Invoke();

                PlayerPrefs.DeleteKey(PendingRewardKey);
                PlayerPrefs.Save();
            }

            // Whatever the outcome, top the slot back up so the next show is likely to
            // be ready immediately. This goes through RequestLoad, which rewinds the
            // waterfall to the unit that last filled (see lastFilledUnitIndex) - i.e. the
            // reload after an impression resumes on whatever unit can actually be relied
            // on rather than paying for another walk over the dry ones above it, and a
            // format that has never filled still starts at the top.
            RequestLoad(format);
        }

        // If the ad failed to actually open, the closed handler above will never run
        // for this attempt, so the caller's onAdUnavailable is invoked from here
        // instead (mirrors what the old per-format code did).
        private void HandleAdShowFailed(AdFormat format, string message)
        {
            Debug.LogWarning($"[AdManager] {FormatSuffix(format)} ad failed to show: {message}");

            FullscreenShowRequest request = activeShow;
            activeShow = null;
            request?.OnAdUnavailable?.Invoke();

            RequestLoad(format);
        }

        // A load came back filled. generation is the attempt this callback belongs to: any
        // value other than the one currently in flight for this format is a stale
        // callback from a superseded request, and answering it here would resolve the
        // wrong request.
        private void HandleAdLoaded(AdFormat format, int generation)
        {
            if (generation != loadGeneration[(int)format])
            {
                // Deliberately not a warning: with the SDK delivering whichever callback
                // lands last, a superseded load is a normal occurrence, and a warning for
                // it would train the reader to ignore warnings.
                Debug.Log($"[AdManager] Ignored a stale {FormatSuffix(format)} load-success callback (generation {generation}) - this format is now on generation {loadGeneration[(int)format]}.");
                return;
            }

            // A filled slot means any pending retry is pointless - cancel it, so a
            // format can never hold a live ad and a retry timer at the same time. The
            // backoff also rewinds here, so the next failure starts from 2s rather than
            // inheriting whatever step an earlier outage reached.
            CancelPendingRetry(format);
            retryBackoffStep[(int)format] = 0;

            // Remember which unit filled, so the next explicit request can resume from it
            // instead of re-walking the whole chain (see lastFilledUnitIndex). Read
            // straight off waterfallIndex, which IssueLoad already clamped into range for
            // the very request this callback belongs to.
            lastFilledUnitIndex[(int)format] = waterfallIndex[(int)format];

            if (format == AdFormat.Banner)
            {
                Debug.Log("[AdManager] Banner loaded successfully.");
            }

            switch (format)
            {
                case AdFormat.Banner:
                    OnBannerAdLoaded?.Invoke();
                    break;
                case AdFormat.Interstitial:
                    OnInterstitialAdLoaded?.Invoke();
                    break;
                case AdFormat.Rewarded:
                    OnRewardedAdLoaded?.Invoke();
                    break;
                default:
                    OnRewardedInterstitialAdLoaded?.Invoke();
                    break;
            }
        }

        private void HandleAdLoadFailed(AdFormat format, int generation, string message)
        {
            // Same guard as HandleAdLoaded: a failure from a superseded request describes
            // an attempt nobody is waiting on any more, and acting on it would fall
            // through (or exhaust) the chain for a request that was already replaced.
            if (generation != loadGeneration[(int)format])
            {
                Debug.Log($"[AdManager] Ignored a stale {FormatSuffix(format)} load-failure callback (generation {generation}) - this format is now on generation {loadGeneration[(int)format]}.");
                return;
            }

            // One warning per failure, carrying the SDK's own message and the unit it
            // came from - with a waterfall in play "which unit" is now the difference
            // between "nothing is filling at all" and "this one unit had no fill, try the
            // next". The retries that follow are logged with Debug.Log instead: a warning
            // every time a backoff-fired load failed would spam the console every 60s for
            // as long as the device stays offline.
            Debug.LogWarning($"[AdManager] {FormatSuffix(format)} ad failed to load (unit '{CurrentUnitId(format)}'): {message}");

            string[] units = UnitsFor(format);

            // The waterfall itself: a failed unit only burns itself. Try the next one
            // down the chain immediately, with no backoff delay - the backoff means
            // "nothing is filling at all", not "this particular unit had no fill", and
            // making the player wait 2s to find out whether the unit below would have
            // filled buys nothing.
            //
            // This is deliberately checked before IsFormatEnabled: falling through is
            // the completion of the one load the caller asked for, not an automatic
            // retry, so a format whose toggle is off still walks the chain of a load it
            // was explicitly asked to issue. Only the backoff below is the automatic
            // repeat that the toggle gates.
            int nextUnit = waterfallIndex[(int)format] + 1;
            if (nextUnit < units.Length)
            {
                waterfallIndex[(int)format] = nextUnit;
                Debug.Log($"[AdManager] {FormatSuffix(format)} waterfall: falling through to unit {nextUnit + 1} of {units.Length} ({units[nextUnit]}).");
                IssueLoad(format);
                return;
            }

            // Every unit had its turn and none of them filled, so whatever unit filled
            // last is stale knowledge: nothing in this chain can be relied on right now.
            // Forgetting it is the only thing that makes the caching in
            // lastFilledUnitIndex self-correct, and it is what sends the next cycle back
            // to the top of the chain rather than parking on the same unit forever.
            lastFilledUnitIndex[(int)format] = -1;

            if (!IsFormatEnabled(format))
            {
                // The developer switched this format off, so no automatic retry is
                // scheduled for it - its Show...Ad already reports back through
                // onAdUnavailable, which is how a caller learns nothing is coming.
                return;
            }

            // Chain exhausted: every unit had its turn and none of them filled. Rewind
            // before the retry, so the backoff retries the whole cycle from the top
            // instead of parking the format on the last (catch-all) unit forever. Only
            // now does the existing exponential backoff apply - to a full cycle, not to
            // one unit.
            waterfallIndex[(int)format] = 0;
            ScheduleRetry(format);
        }

        // The single place that asks the platform for an ad. Every explicit path funnels
        // through here - startup, the post-show reload, a manual Load...Ad - so an
        // explicit request always rewinds the backoff to its first step. It also sets the
        // waterfall, which normally means "offer the best-paying unit the first shot"
        // (waterfallIndex 0) but resumes from the unit that last filled whenever the
        // format already knows of one - see lastFilledUnitIndex for why, and for the
        // trade-off that buys.
        private void RequestLoad(AdFormat format)
        {
            CancelPendingRetry(format);
            retryBackoffStep[(int)format] = 0;

            int remembered = lastFilledUnitIndex[(int)format];
            if (remembered < 0 || remembered >= UnitsFor(format).Length)
            {
                // No remembered fill for this format yet, or the chain it remembered has
                // shrunk underneath it - start over at the top in both cases.
                remembered = 0;
            }

            waterfallIndex[(int)format] = remembered;
            IssueLoad(format);
        }

        // The backoff-driven retry must NOT go through RequestLoad: that rewinds the
        // step to zero, which would pin every retry at the first 2s step for as long as
        // the device keeps failing. A retry that is worth scheduling twice has to climb
        // the ladder, so it issues the load directly and leaves the step where
        // ScheduleRetry put it. It likewise must not rewind the waterfall: the
        // chain-exhausted path already reset the index, so this retries the whole cycle
        // from the top instead of restarting it a second time.
        private void RetryLoad(AdFormat format)
        {
            IssueLoad(format);
        }

        // Asks the platform for the ad unit this format's waterfall currently points at,
        // passing the id along with the request (the platform never owns unit ids). A
        // chain with nothing valid in it is reported and the load is skipped - neither a
        // silent no-op nor a null id handed to the SDK.
        private void IssueLoad(AdFormat format)
        {
            string[] units = UnitsFor(format);

            if (units.Length == 0)
            {
                Debug.LogError(
                    $"[AdManager] No ad unit id configured for {FormatSuffix(format)}, so no {FormatSuffix(format)} ad can be loaded. " +
                    $"Fill in '{FormatSuffix(format)} Ad Unit Id' (and leave 'Use {FormatSuffix(format)} Waterfall' off), " +
                    $"or add a unit to the '{WaterfallListName(format)}' list."
                );
                return;
            }

            // Defensive clamp: an index left over from a longer chain (a unit deleted in
            // the Inspector while a load was in flight) must never walk off either end.
            int index = Mathf.Clamp(waterfallIndex[(int)format], 0, units.Length - 1);
            waterfallIndex[(int)format] = index;

            // Bump the generation BEFORE handing the request over, so the value the
            // platform echoes back on its callbacks is the one this request owns and every
            // earlier in-flight load is immediately superseded. Never bumped when the load
            // is skipped above: there is no request whose callbacks need superseding then.
            loadGeneration[(int)format]++;

            platform.RequestLoad(format, units[index], loadGeneration[(int)format]);
        }

        // The ordered unit chain a format resolves to for a load. Every format is
        // configured the same two ways: with its own use...Waterfall toggle ON it walks
        // its own chain (null/empty entries dropped, configured order kept), and with the
        // toggle OFF - the default, and the only state a pre-waterfall scene can
        // deserialize into - it resolves its single ...AdUnitId exactly as it always did.
        // NormalizeUnitChain and SingleUnit are what keep all four formats on the same
        // code path, so a single-unit format is one toggle away from a real waterfall.
        // Never returns null; an all-empty chain yields new string[0], which IssueLoad
        // reports and skips.
        private string[] UnitsFor(AdFormat format)
        {
            return UseWaterfall(format)
                ? NormalizeUnitChain(ChainFor(format))
                : SingleUnit(SingularUnitId(format));
        }

        // A one-element chain, so a format with a single unit runs through exactly the
        // same waterfall code as a multi-unit one. An unset field yields an empty chain,
        // which IssueLoad reports and skips - so the caller never sees null or a
        // zero-length array.
        private static string[] SingleUnit(string adUnitId)
        {
            return string.IsNullOrEmpty(adUnitId)
                ? new string[0]
                : new[] { adUnitId };
        }

        private static string[] NormalizeUnitChain(string[] units)
        {
            if (units == null)
            {
                return new string[0];
            }

            int validCount = 0;
            for (int i = 0; i < units.Length; i++)
            {
                if (!string.IsNullOrEmpty(units[i]))
                {
                    validCount++;
                }
            }

            string[] normalized = new string[validCount];
            int write = 0;
            for (int i = 0; i < units.Length; i++)
            {
                if (!string.IsNullOrEmpty(units[i]))
                {
                    normalized[write++] = units[i];
                }
            }

            return normalized;
        }

        // The unit id a format's waterfall is currently pointed at, for logging. Never
        // throws on an empty chain.
        private string CurrentUnitId(AdFormat format)
        {
            string[] units = UnitsFor(format);
            if (units.Length == 0)
            {
                return "<none configured>";
            }

            return units[Mathf.Clamp(waterfallIndex[(int)format], 0, units.Length - 1)];
        }

        private void CancelPendingRetry(AdFormat format)
        {
            int index = (int)format;
            Coroutine routine = pendingRetryCoroutines[index];
            if (routine == null)
            {
                return;
            }

            StopCoroutine(routine);
            pendingRetryCoroutines[index] = null;
        }

        private void ScheduleRetry(AdFormat format)
        {
            int index = (int)format;

            // Never more than one pending retry per format, whatever the failure rate.
            if (pendingRetryCoroutines[index] != null)
            {
                return;
            }

            float delay = RetryBackoffSteps[Mathf.Min(retryBackoffStep[index], RetryBackoffSteps.Length - 1)];

            // Advance (and clamp) the step before sleeping, so the step described is the
            // one that will be used after this sleep ends.
            retryBackoffStep[index] = Mathf.Min(retryBackoffStep[index] + 1, RetryBackoffSteps.Length);

            pendingRetryCoroutines[index] = StartCoroutine(RetryAfterBackoff(format, delay));
        }

        private IEnumerator RetryAfterBackoff(AdFormat format, float delay)
        {
            // Realtime rather than scaled: a paused game (timeScale 0) shouldn't stretch
            // a 2s backoff into something absurd. The coroutine belongs to this
            // DontDestroyOnLoad component, so it survives scene loads and is torn down
            // in OnDestroy along with everything else.
            yield return new WaitForSecondsRealtime(delay);

            pendingRetryCoroutines[(int)format] = null;

            Debug.Log($"[AdManager] Retrying {FormatSuffix(format)} load after {delay}s backoff.");

            // Re-check the toggle: it is a serialized field and can be flipped by
            // another script while the game is running.
            if (!IsFormatEnabled(format))
            {
                yield break;
            }

            // RetryLoad, not RequestLoad: see its comment. Going through RequestLoad here
            // would rewind the backoff and make every retry 2s instead of escalating.
            RetryLoad(format);
        }

        private void StopAllRetries()
        {
            for (int i = 0; i < AdFormatCount; i++)
            {
                pendingRetryCoroutines[i] = null;
            }

            StopAllCoroutines();
        }

        // ===================== PENDING REWARD RECOVERY =====================

        // Reads (and clears) the marker left behind by a session that earned a reward
        // but never got to pay it out, and tells the game about it exactly once per
        // launch - the key is deleted before the event is raised, so even a second call
        // in the same launch would be a no-op.
        private void RecoverPendingReward()
        {
            if (!PlayerPrefs.HasKey(PendingRewardKey))
            {
                return;
            }

            string format = PlayerPrefs.GetString(PendingRewardKey, string.Empty);
            PlayerPrefs.DeleteKey(PendingRewardKey);
            PlayerPrefs.Save();

            Debug.LogWarning(
                $"[AdManager] A reward earned in the previous session ({format}) was never paid out because the app was closed before the ad's close handler ran - recovering it now via OnPendingRewardRecovered."
            );
            OnPendingRewardRecovered?.Invoke();
        }

        private static string PendingRewardValue(AdFormat format)
        {
            return format == AdFormat.Rewarded
                ? PendingRewardRewardedValue
                : PendingRewardRewardedInterstitialValue;
        }

        // ===================== CONSENT (UMP) =====================

        // Gathers consent before the SDK initializes. A consent error is logged and
        // then ignored: ads are never blocked on a consent failure, only on a
        // CanRequestAds() that explicitly says no.
        private IEnumerator GatherConsent()
        {
#if EASY_ADMOB_GOOGLE_MOBILE_ADS && !UNITY_EDITOR
            Debug.Log("[AdManager] Gathering consent (UMP) before initializing the SDK.");

            bool consentInfoUpdated = false;
            ConsentInformation.Update(new ConsentRequestParameters(), (FormError error) =>
            {
                if (error != null)
                {
                    Debug.LogWarning(
                        $"[AdManager] ConsentInformation.Update failed: {error.Message} - continuing anyway so ads are never blocked by a consent error."
                    );
                }

                consentInfoUpdated = true;
            });

            yield return new WaitUntil(() => consentInfoUpdated);

            if (ConsentInformation.ConsentStatus == ConsentStatus.Required
                || ConsentInformation.PrivacyOptionsRequirementStatus == PrivacyOptionsRequirementStatus.Required)
            {
                Debug.Log("[AdManager] Consent is required - loading and showing the consent form.");

                bool consentFormDismissed = false;
                ConsentForm.LoadAndShowConsentFormIfRequired((FormError error) =>
                {
                    if (error != null)
                    {
                        Debug.LogWarning(
                            $"[AdManager] Consent form error: {error.Message} - continuing anyway so ads are never blocked by a consent error."
                        );
                    }

                    consentFormDismissed = true;
                });

                yield return new WaitUntil(() => consentFormDismissed);
            }
            else
            {
                Debug.Log("[AdManager] Consent is not required on this device.");
            }
#else
            // Under UNITY_EDITOR the flow is simulated and must never be gated on
            // consent - there is no UMP implementation for a device we don't have, so
            // pretending otherwise would just block the whole simulated path.
            Debug.Log("[EasyAdMob] Editor simulation: consent treated as NotRequired, no UMP call is made.");
            yield break;
#endif
        }

        // Whether the first AdRequest may be fired at all. Simulated path is always
        // allowed through (there is nothing real to be non-compliant about); the real
        // path defers to the UMP answer gathered above.
        private bool CanRequestAds()
        {
#if EASY_ADMOB_GOOGLE_MOBILE_ADS && !UNITY_EDITOR
            return ConsentInformation.CanRequestAds();
#else
            return true;
#endif
        }

        // ===================== FORMAT HELPERS =====================

        // The per-format field plumbing. Each of the four formats configures the same
        // four things - one single unit id, one chain, one waterfall toggle, one test-id
        // default - and every piece of shared control flow (UnitsFor, the migration, the
        // error message in IssueLoad) reaches them through these accessors instead of
        // its own switch, so the four formats can never drift apart.

        // The serialized chain field itself, i.e. the raw array the Inspector edits - not
        // normalized, so it can still be null or hold blank entries.
        private string[] ChainFor(AdFormat format)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    return bannerAdUnitIds;
                case AdFormat.Interstitial:
                    return interstitialAdUnitIds;
                case AdFormat.Rewarded:
                    return rewardedAdUnitIds;
                default:
                    return rewardedInterstitialAdUnitIds;
            }
        }

        // Writes a chain back, which only the migration does: promoting the legacy
        // single-unit value into the first slot.
        private void SetChain(AdFormat format, string[] units)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    bannerAdUnitIds = units;
                    break;
                case AdFormat.Interstitial:
                    interstitialAdUnitIds = units;
                    break;
                case AdFormat.Rewarded:
                    rewardedAdUnitIds = units;
                    break;
                default:
                    rewardedInterstitialAdUnitIds = units;
                    break;
            }
        }

        // The single unit id a format uses while its waterfall toggle is off. The four
        // fields keep their exact serialized names forever (see the migration section):
        // every scene written before the waterfalls existed stores exactly these.
        private string SingularUnitId(AdFormat format)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    return bannerAdUnitId;
                case AdFormat.Interstitial:
                    return interstitialAdUnitId;
                case AdFormat.Rewarded:
                    return rewardedAdUnitId;
                default:
                    return rewardedInterstitialAdUnitId;
            }
        }

        // Whether this format resolves its chain or its single unit.
        private bool UseWaterfall(AdFormat format)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    return useBannerWaterfall;
                case AdFormat.Interstitial:
                    return useInterstitialWaterfall;
                case AdFormat.Rewarded:
                    return useRewardedWaterfall;
                default:
                    return useRewardedInterstitialWaterfall;
            }
        }

        // The untouched test-id default for a format, i.e. the value a chain (or a legacy
        // single field) holds when nobody has configured that format yet.
        private static string WaterfallDefaultUnitId(AdFormat format)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    return BannerWaterfallDefaultUnitId;
                case AdFormat.Interstitial:
                    return InterstitialWaterfallDefaultUnitId;
                case AdFormat.Rewarded:
                    return RewardedWaterfallDefaultUnitId;
                default:
                    return RewardedInterstitialWaterfallDefaultUnitId;
            }
        }

        // The Inspector name of a format's chain, for log and error messages that have to
        // point a human at the right list.
        private static string WaterfallListName(AdFormat format)
        {
            return $"{FormatSuffix(format)} Ad Units (waterfall)";
        }

        // The legacy value this format's chain was last promoted from, or "" when the
        // migration has never promoted one for it. Never null, so callers can compare
        // against it directly.
        private string MigrationSource(AdFormat format)
        {
            return adUnitMigrationSources[(int)format] ?? string.Empty;
        }

        // Whether this format is allowed to be (and stay) loaded on its own. It doubles
        // as the retry gate: a disabled format never auto-retries either.
        private bool IsFormatEnabled(AdFormat format)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    return loadBannerOnStart;
                case AdFormat.Interstitial:
                    return loadInterstitialOnStart;
                case AdFormat.RewardedInterstitial:
                    return loadRewardedInterstitialOnStart;
                default:
                    // The standard rewarded format has no toggle - it has always been
                    // loaded unconditionally at startup.
                    return true;
            }
        }

        private static string FormatSuffix(AdFormat format)
        {
            switch (format)
            {
                case AdFormat.Banner:
                    return "Banner";
                case AdFormat.Interstitial:
                    return "Interstitial";
                case AdFormat.Rewarded:
                    return "Rewarded";
                default:
                    return "RewardedInterstitial";
            }
        }

        private void OnDestroy()
        {
            // Stop every timer owned by this component: the backoff retries here, plus
            // whatever the simulated backend started on this same component. Leaving a
            // retry running on a destroyed manager would resurrect a singleton that no
            // longer exists.
            StopAllRetries();

            // Guarded because OnDestroy also runs when the component was never enabled
            // (so Awake never built a platform).
            platform?.TearDown();

            if (Instance == this)
            {
                Instance = null;
            }
        }

        /// <summary>
        /// Callbacks owed to the caller by the fullscreen ad that is currently up. Kept
        /// in one slot because the SDK only ever allows a single fullscreen ad at a
        /// time (Show consumes the ad object), which is exactly why the reward-gating
        /// and settle-on-close logic can live in AdManager instead of being re-attached
        /// to every ad object.
        /// </summary>
        private sealed class FullscreenShowRequest
        {
            public AdFormat Format;
            public Action OnRewardSuccess;
            public Action OnAdUnavailable;
            public bool RewardGranted;
        }

        /// <summary>
        /// The platform seam. Everything in here is a raw operation plus the raw
        /// callbacks the SDK hands back; retries, consent gating, reward settling, the
        /// public API and the events all live in AdManager exactly once.
        /// </summary>
        private abstract class AdPlatform
        {
            // False only for UnavailableAdPlatform, which is how Start knows to log the
            // familiar "SDK missing / symbol not defined" warning and give up.
            public abstract bool IsAvailable { get; }

            // Resolves SDK initialization. Returns an enumerator so the coroutine can
            // park on the SDK's own init callback without AdManager having to know how
            // that callback is signalled.
            public abstract IEnumerator Initialize();

            // Asks for an ad of this format for ONE specific ad unit id. The platform takes the
            // id per request instead of owning its own copy, because AdManager is what
            // knows which unit of a format's waterfall is being tried (see UnitsFor) -
            // and which unit failed when a load comes back empty.
            //
            // generation is that request's generation (see AdManager.loadGeneration): the
            // platform has to hand it straight back on the load callbacks, which is the
            // only way AdManager can tell a fresh load's result from a superseded one. It
            // is a plain value, never platform state - the platform does not own the
            // counter, it only echoes the number it was given.
            public abstract void RequestLoad(AdFormat format, string adUnitId, int generation);

            // Loaded-but-not-necessarily-showable (the banner uses this; a loaded
            // banner stays "loaded" while hidden).
            public abstract bool IsLoaded(AdFormat format);

            // Loaded AND showable right now.
            public abstract bool CanShow(AdFormat format);

            public abstract void ShowBanner();
            public abstract void HideBanner();
            public abstract void DestroyBanner();

            // Starts showing a fullscreen ad. Implementations consume the ad object
            // exactly like the real SDK does once Show() has been called.
            public abstract void ShowFullscreen(AdFormat format);

            // Release every native/SDK object without touching the managed callbacks.
            public abstract void TearDown();

            // LOAD callbacks only: these two carry the generation of the request they answer,
            // because a load is asynchronous and a second load can be issued while the
            // first is still in flight, so "which result arrived last" says nothing about
            // "which request is current". Everything the SDK fires for a specific ad
            // OBJECT must NOT get a generation parameter, and deliberately does not:
            //
            //   AdOpened / AdClosed / RewardEarned / ShowFailed
            //
            // Those are attached to one loaded ad at a time (see
            // AttachFullscreenCallbacks), and that ad object is itself the identity -
            // there is no way for two of them to be in flight for the same request, and
            // the show/reward/close sequence always belongs to the ad that was actually
            // shown. Adding a generation to them would compile, would look harmless, and
            // would start dropping perfectly good show callbacks the moment a load was
            // superseded. Do not "helpfully" add one.
            public event Action<AdFormat, int> LoadSucceeded;

            public event Action<AdFormat, int, string> LoadFailed;

            public event Action<AdFormat> AdOpened;
            public event Action<AdFormat> AdClosed;

            // The SDK's own reward callback, i.e. it fires while the ad is still on
            // screen. AdManager parks the reward here and pays it on close.
            public event Action<AdFormat> RewardEarned;

            public event Action<AdFormat, string> ShowFailed;

            // Events may only be raised from the type that declares them, so the
            // implementations go through these one-line helpers instead of touching the
            // events directly.
            protected void RaiseLoadSucceeded(AdFormat format, int generation) => LoadSucceeded?.Invoke(format, generation);

            protected void RaiseLoadFailed(AdFormat format, int generation, string message) => LoadFailed?.Invoke(format, generation, message);

            protected void RaiseAdOpened(AdFormat format) => AdOpened?.Invoke(format);

            protected void RaiseAdClosed(AdFormat format) => AdClosed?.Invoke(format);

            protected void RaiseRewardEarned(AdFormat format) => RewardEarned?.Invoke(format);

            protected void RaiseShowFailed(AdFormat format, string message) => ShowFailed?.Invoke(format, message);
        }

#if EASY_ADMOB_GOOGLE_MOBILE_ADS && UNITY_EDITOR
        /// <summary>
        /// Editor-only stand-in for the Google Mobile Ads SDK. The Android plugin that
        /// implements the real API is Editor-disabled, so entering play mode with the
        /// SDK define set used to do nothing but log a warning; this backend instead
        /// reproduces the whole flow (initialize -> load -> readiness -> show ->
        /// reward -> close -> reload -> retry) with the SDK's timing semantics, so the
        /// showcase scene and a game's ad-gated flow can be exercised with no device.
        ///
        /// It is compiled only for the Editor, so a device build can never accidentally
        /// ship it, and it never calls into GoogleMobileAds.Api at all.
        /// </summary>
        private sealed class SimulatedAdPlatform : AdPlatform
        {
            // Where inside the simulated fullscreen ad the reward callback fires. The
            // real SDK rewards the player a moment before the ad is dismissed, and both
            // the pending-reward design and the existing reward-gating comments rely on
            // that ordering, so the simulation reproduces it rather than firing reward
            // and close in the same frame.
            private const float RewardCallbackFraction = 0.6f;

            // Substring that marks a simulated ad unit as permanently dry. See
            // SimulateLoad - it is a test hook, not a feature a device build ever sees.
            private const string SimulatedFailureMarker = "FAIL";

            private readonly MonoBehaviour host;
            private readonly float loadDelay;
            private readonly float failureRate;
            private readonly float duration;

            private readonly bool[] loaded = new bool[AdFormatCount];
            private readonly Coroutine[] pendingLoads = new Coroutine[AdFormatCount];
            private Coroutine pendingShow;

            public SimulatedAdPlatform(MonoBehaviour host, float loadDelay, float failureRate, float duration)
            {
                this.host = host;
                this.loadDelay = loadDelay;
                this.failureRate = failureRate;
                this.duration = duration;
            }

            public override bool IsAvailable => true;

            public override IEnumerator Initialize()
            {
                Debug.Log("[EasyAdMob] Editor simulation: MobileAds.Initialize skipped - the SDK's Android implementation is Editor-disabled, so nothing is really initialized.");
                yield return null;
            }

            public override void RequestLoad(AdFormat format, string adUnitId, int generation)
            {
                // Cancelling the old coroutine is what stops the previous attempt from
                // ever reporting back; the generation it was told to echo is what would
                // have stopped it if it had not been cancelled in time (a coroutine that
                // is already past its last yield still runs to completion).
                StopPendingLoad(format);
                loaded[(int)format] = false;

                pendingLoads[(int)format] = host.StartCoroutine(SimulateLoad(format, adUnitId, generation));
            }

            private IEnumerator SimulateLoad(AdFormat format, string adUnitId, int generation)
            {
                // The simulation stands in for one real request against one real ad unit
                // id, and the waterfall can walk several of them for the same format in a
                // row, so the log says which unit this attempt is standing in for.
                Debug.Log($"[EasyAdMob] Editor simulation: requesting {FormatSuffix(format)} ad unit '{adUnitId}'.");

                yield return new WaitForSecondsRealtime(loadDelay);

                pendingLoads[(int)format] = null;

                // Deterministic by default (rate 0), but a non-zero rate exercises the
                // same failure path - and therefore the backoff retry - as a real
                // network error.
                if (failureRate > 0f && UnityEngine.Random.value < failureRate)
                {
                    Debug.Log($"[EasyAdMob] Editor simulation: {FormatSuffix(format)} load forced to fail (failure rate {failureRate:P0}).");
                    RaiseLoadFailed(format, generation, $"simulated load failure (failure rate {failureRate:P0}).");
                    yield break;
                }

                // A deliberate test hook: any unit id containing the marker is forced to
                // fail, which is the only way to exercise "unit 1 dry, fall through to
                // unit 2" in Editor play mode with no device. simulatedLoadFailureRate
                // cannot do it - it fails every unit, so it can never demonstrate a
                // fallthrough that ends in a successful load.
                //
                // Only ever matched, never rewritten: the unit still takes its place in
                // the chain and burns its own request exactly like a real dry unit, so
                // the failure path it exercises is the real one. This lives in
                // SimulatedAdPlatform and nowhere else, so a device build and the real
                // SDK path can never see it - and a real unit id must never contain the
                // marker, which is why it is spelled to never look like an ad unit.
                if (adUnitId != null && adUnitId.IndexOf(SimulatedFailureMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Debug.Log($"[EasyAdMob] Editor simulation: {FormatSuffix(format)} ad unit '{adUnitId}' forced to fail (it contains the simulation failure marker '{SimulatedFailureMarker}').");
                    RaiseLoadFailed(format, generation, "simulated load failure (unit contains the simulation failure marker).");
                    yield break;
                }

                loaded[(int)format] = true;
                Debug.Log($"[EasyAdMob] Editor simulation: {FormatSuffix(format)} ad loaded after {loadDelay:F2}s.");
                RaiseLoadSucceeded(format, generation);
            }

            public override bool IsLoaded(AdFormat format)
            {
                return loaded[(int)format];
            }

            public override bool CanShow(AdFormat format)
            {
                // Same contract as the real SDK: an ad can only be shown once, from the
                // moment it is loaded until the moment Show() consumes it.
                return loaded[(int)format];
            }

            public override void ShowBanner()
            {
                Debug.Log("[EasyAdMob] Editor simulation: banner shown.");
            }

            public override void HideBanner()
            {
                Debug.Log("[EasyAdMob] Editor simulation: banner hidden.");
            }

            public override void DestroyBanner()
            {
                StopPendingLoad(AdFormat.Banner);
                loaded[(int)AdFormat.Banner] = false;
            }

            public override void ShowFullscreen(AdFormat format)
            {
                // Consume the ad, exactly like the real SDK dropping its reference the
                // instant Show() is called.
                loaded[(int)format] = false;

                RaiseAdOpened(format);

                pendingShow = host.StartCoroutine(SimulateFullscreen(format));
            }

            private IEnumerator SimulateFullscreen(AdFormat format)
            {
                float rewardAt = duration * RewardCallbackFraction;

                yield return new WaitForSecondsRealtime(rewardAt);
                RaiseRewardEarned(format);

                yield return new WaitForSecondsRealtime(duration - rewardAt);
                pendingShow = null;

                Debug.Log($"[EasyAdMob] Editor simulation: {FormatSuffix(format)} ad closed after {duration:F2}s on screen.");
                RaiseAdClosed(format);
            }

            public override void TearDown()
            {
                for (int i = 0; i < AdFormatCount; i++)
                {
                    StopPendingLoad((AdFormat)i);
                    loaded[i] = false;
                }

                if (pendingShow != null)
                {
                    host.StopCoroutine(pendingShow);
                    pendingShow = null;
                }
            }

            private void StopPendingLoad(AdFormat format)
            {
                int index = (int)format;
                Coroutine routine = pendingLoads[index];
                if (routine == null)
                {
                    return;
                }

                host.StopCoroutine(routine);
                pendingLoads[index] = null;
            }
        }
#endif

#if EASY_ADMOB_GOOGLE_MOBILE_ADS && !UNITY_EDITOR
        /// <summary>
        /// The real thing: Google Mobile Ads on a device build. Compiled only when the
        /// SDK define is present AND we are not in the Editor, because every call in
        /// here would fail in play mode (the Android half of the SDK is
        /// Editor-disabled) - that is what SimulatedAdPlatform is for.
        ///
        /// It also deliberately never attaches bookkeeping: it reports raw SDK events
        /// up to AdManager, which owns the retries, the reward gating and the reloading.
        /// </summary>
        private sealed class GoogleMobileAdsAdPlatform : AdPlatform
        {
            // No unit-id fields any more: every ad unit id arrives with the request that wants it
            // (see AdPlatform.RequestLoad), because AdManager's waterfall is what decides
            // which id is being tried. Only bannerPosition is still construction-time
            // state - where a banner sits is a layout concern, not an ad-unit concern.
            private readonly AdPosition bannerPosition;

            private BannerView bannerView;
            private bool bannerLoaded;
            private InterstitialAd interstitialAd;
            private RewardedAd rewardedAd;
            private RewardedInterstitialAd rewardedInterstitialAd;

            public GoogleMobileAdsAdPlatform(AdPosition bannerPosition)
            {
                this.bannerPosition = bannerPosition;
            }

            public override bool IsAvailable => true;

            public override IEnumerator Initialize()
            {
                bool initialized = false;
                MobileAds.Initialize((InitializationStatus initStatus) => { initialized = true; });

                yield return new WaitUntil(() => initialized);
            }

            public override void RequestLoad(AdFormat format, string adUnitId, int generation)
            {
                switch (format)
                {
                    case AdFormat.Banner:
                        LoadBanner(adUnitId, generation);
                        break;
                    case AdFormat.Interstitial:
                        LoadInterstitial(adUnitId, generation);
                        break;
                    case AdFormat.Rewarded:
                        LoadRewarded(adUnitId, generation);
                        break;
                    default:
                        LoadRewardedInterstitial(adUnitId, generation);
                        break;
                }
            }

            private void LoadBanner(string adUnitId, int generation)
            {
                // A reload always rebuilds the BannerView from scratch, so a stale view
                // can never linger behind a failed attempt.
                DestroyBanner();

                int deviceWidth = MobileAds.Utils.GetDeviceSafeWidth();

                AdSize adSize =
                    AdSize.GetCurrentOrientationAnchoredAdaptiveBannerAdSizeWithWidth(deviceWidth);

                bannerView = new BannerView(
                    adUnitId,
                    adSize,
                    bannerPosition
                );

                bannerView.OnBannerAdLoaded += () =>
                {
                    bannerLoaded = true;
                    RaiseLoadSucceeded(AdFormat.Banner, generation);
                };

                bannerView.OnBannerAdLoadFailed += (LoadAdError error) =>
                {
                    bannerLoaded = false;
                    RaiseLoadFailed(AdFormat.Banner, generation, error?.GetMessage() ?? "unknown error");
                };

                bannerView.LoadAd(new AdRequest());
            }

            // Each of these carries the generation it was issued with through to the
            // callback, so AdManager can throw away the result of a load that a newer
            // request has already superseded. Note that this guards only the LOAD
            // callback: the show/close/reward callbacks are attached to the loaded ad
            // object itself further down and are deliberately generation-free.
            private void LoadInterstitial(string adUnitId, int generation)
            {
                InterstitialAd.Load(adUnitId, new AdRequest(), (InterstitialAd ad, LoadAdError error) =>
                {
                    if (error != null || ad == null)
                    {
                        interstitialAd = null;
                        RaiseLoadFailed(AdFormat.Interstitial, generation, error?.GetMessage() ?? "unknown error");
                        return;
                    }

                    interstitialAd = ad;
                    AttachFullscreenCallbacks(ad, AdFormat.Interstitial);
                    RaiseLoadSucceeded(AdFormat.Interstitial, generation);
                });
            }

            private void LoadRewarded(string adUnitId, int generation)
            {
                RewardedAd.Load(adUnitId, new AdRequest(), (RewardedAd ad, LoadAdError error) =>
                {
                    if (error != null || ad == null)
                    {
                        rewardedAd = null;
                        RaiseLoadFailed(AdFormat.Rewarded, generation, error?.GetMessage() ?? "unknown error");
                        return;
                    }

                    rewardedAd = ad;
                    AttachFullscreenCallbacks(ad, AdFormat.Rewarded);
                    RaiseLoadSucceeded(AdFormat.Rewarded, generation);
                });
            }

            private void LoadRewardedInterstitial(string adUnitId, int generation)
            {
                RewardedInterstitialAd.Load(adUnitId, new AdRequest(), (RewardedInterstitialAd ad, LoadAdError error) =>
                {
                    if (error != null || ad == null)
                    {
                        rewardedInterstitialAd = null;
                        RaiseLoadFailed(AdFormat.RewardedInterstitial, generation, error?.GetMessage() ?? "unknown error");
                        return;
                    }

                    rewardedInterstitialAd = ad;
                    AttachFullscreenCallbacks(ad, AdFormat.RewardedInterstitial);
                    RaiseLoadSucceeded(AdFormat.RewardedInterstitial, generation);
                });
            }

            // Attached at load time rather than at show time so the events can't be
            // missed by a show that happens immediately after the load callback.
            private void AttachFullscreenCallbacks(InterstitialAd ad, AdFormat format)
            {
                ad.OnAdFullScreenContentOpened += () => RaiseAdOpened(format);
                ad.OnAdFullScreenContentClosed += () => RaiseAdClosed(format);
                ad.OnAdFullScreenContentFailed += (AdError error) =>
                    RaiseShowFailed(format, error?.GetMessage() ?? "unknown error");
            }

            private void AttachFullscreenCallbacks(RewardedAd ad, AdFormat format)
            {
                ad.OnAdFullScreenContentOpened += () => RaiseAdOpened(format);
                ad.OnAdFullScreenContentClosed += () => RaiseAdClosed(format);
                ad.OnAdFullScreenContentFailed += (AdError error) =>
                    RaiseShowFailed(format, error?.GetMessage() ?? "unknown error");
            }

            private void AttachFullscreenCallbacks(RewardedInterstitialAd ad, AdFormat format)
            {
                ad.OnAdFullScreenContentOpened += () => RaiseAdOpened(format);
                ad.OnAdFullScreenContentClosed += () => RaiseAdClosed(format);
                ad.OnAdFullScreenContentFailed += (AdError error) =>
                    RaiseShowFailed(format, error?.GetMessage() ?? "unknown error");
            }

            public override bool IsLoaded(AdFormat format)
            {
                switch (format)
                {
                    case AdFormat.Banner:
                        return bannerView != null && bannerLoaded;
                    case AdFormat.Interstitial:
                        return interstitialAd != null;
                    case AdFormat.Rewarded:
                        return rewardedAd != null;
                    default:
                        return rewardedInterstitialAd != null;
                }
            }

            public override bool CanShow(AdFormat format)
            {
                switch (format)
                {
                    case AdFormat.Banner:
                        return IsLoaded(AdFormat.Banner);
                    case AdFormat.Interstitial:
                        return interstitialAd != null && interstitialAd.CanShowAd();
                    case AdFormat.Rewarded:
                        return rewardedAd != null && rewardedAd.CanShowAd();
                    default:
                        return rewardedInterstitialAd != null && rewardedInterstitialAd.CanShowAd();
                }
            }

            public override void ShowBanner()
            {
                bannerView?.Show();
            }

            public override void HideBanner()
            {
                bannerView?.Hide();
            }

            public override void DestroyBanner()
            {
                if (bannerView != null)
                {
                    bannerView.Destroy();
                    bannerView = null;
                    bannerLoaded = false;
                }
            }

            public override void ShowFullscreen(AdFormat format)
            {
                switch (format)
                {
                    case AdFormat.Interstitial:
                        interstitialAd.Show();
                        interstitialAd = null;
                        break;

                    case AdFormat.Rewarded:
                        rewardedAd.Show((Reward reward) =>
                        {
                            Debug.Log($"[AdManager] Reward earned: {reward.Type}");
                            RaiseRewardEarned(AdFormat.Rewarded);
                        });
                        rewardedAd = null;
                        break;

                    case AdFormat.RewardedInterstitial:
                        rewardedInterstitialAd.Show((Reward reward) =>
                        {
                            RaiseRewardEarned(AdFormat.RewardedInterstitial);
                        });
                        rewardedInterstitialAd = null;
                        break;
                }
            }

            public override void TearDown()
            {
                DestroyBanner();

                rewardedAd?.Destroy();
                rewardedAd = null;

                interstitialAd?.Destroy();
                interstitialAd = null;

                rewardedInterstitialAd?.Destroy();
                rewardedInterstitialAd = null;
            }
        }
#endif

#if !EASY_ADMOB_GOOGLE_MOBILE_ADS
        /// <summary>
        /// Stand-in for when the SDK isn't imported (or EASY_ADMOB_GOOGLE_MOBILE_ADS is
        /// not defined). It exists so the public API, the retry timers and the events
        /// stay in exactly one place instead of being duplicated behind #if in every
        /// method: this implementation simply reports "nothing available" and Start logs
        /// the familiar warning.
        /// </summary>
        private sealed class UnavailableAdPlatform : AdPlatform
        {
            public override bool IsAvailable => false;

            public override IEnumerator Initialize()
            {
                yield break;
            }

            // Still a no-op: with no SDK there is nothing to load, whatever unit id or generation
            // the request happens to carry.
            public override void RequestLoad(AdFormat format, string adUnitId, int generation)
            {
            }

            public override bool IsLoaded(AdFormat format)
            {
                return false;
            }

            public override bool CanShow(AdFormat format)
            {
                return false;
            }

            public override void ShowBanner()
            {
            }

            public override void HideBanner()
            {
            }

            public override void DestroyBanner()
            {
            }

            public override void ShowFullscreen(AdFormat format)
            {
            }

            public override void TearDown()
            {
            }
        }
#endif
    }
}
