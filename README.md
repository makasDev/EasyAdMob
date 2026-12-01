<h1 align="center">EasyAdMob for Unity</h1>

<p align="center">
  <img src="icon.png" alt="EasyAdMob Icon" width="128" height="128">
</p>

<p align="center">
  A lightweight, plug-and-play Unity Package Manager (UPM) wrapper for <strong>Google Mobile Ads (AdMob)</strong>. Designed to eliminate boilerplate code and streamline setup across your Unity games with standard AdMob formats (Adaptive Banners, Interstitials, Rewarded, and Rewarded Interstitials).
</p>

---

## Features

* **One-Click Scene Setup:** Custom Unity Editor wizard (`Tools > EasyAdMob > Setup Wizard`) to instantiate and configure `AdManager` instantly.
* **Auto Showcase Scene:** Generates an isolated UI demo scene equipped with pre-wired buttons to test all ad formats right out of the box.
* **Dependency Automation:** Built-in SDK downloader directly inside Unity Editor.
* **Next-Gen SDK Switching:** One-click migration to Google's Next-Gen Android SDK architecture, right from the wizard.
* **Persistent, Validated IDs:** App/Ad Unit IDs you enter are validated against AdMob's real ID format, remembered between sessions, and clearly marked as test vs. custom in the wizard UI.
* **Project-Wide ID Sync:** Applying IDs updates every `AdManager` across every scene in your Build Settings, not just the one you have open.
* **Clean Singleton Architecture:** Call ads anywhere in your codebase with `using EasyAdMob;`.
* **Delegate Rewards:** Lambda/action callbacks to grant in-game items upon ad completion, with readiness checked internally.
* **Per-format Load Toggles:** Banner, interstitial and rewarded interstitial each have their own `Load...OnStart` switch, so you only pay for the formats you actually use. A switched-off format is never loaded and its `Show...Ad` simply calls `onAdUnavailable`.
* **Per-format Ad Unit Waterfalls:** Banner, interstitial, rewarded and rewarded interstitial each support an ordered chain of ad units behind their own **Use a waterfall of ad units** checkbox (off by default), tried top to bottom — first shot at your highest-floor unit, with progressively cheaper catch-alls below it as a fallback.
* **Optional Rewarded Preloading:** Tick **Preload all rewarded units** (off by default) and every rewarded unit loads at start-up and is kept warm. A tap shows the first unit in the list that is ready, only the unit that was used reloads after a watch, and an unused unit refreshes itself when its ad expires.
* **Automatic Retry with Exponential Backoff:** A failed load is retried at `2s → 5s → 15s → 60s → 60s…` per format, one pending attempt at a time, and the backoff rewinds on every explicit load.
* **UMP Consent Flow:** Optional consent gathering before the SDK initializes, so requests are never fired without the consent the user has given.
* **Rewards Survive Being Killed Mid-Ad:** A reward earned while the app is being backgrounded or closed is parked in `PlayerPrefs` and handed back to you on the next launch via `OnPendingRewardRecovered`.
* **Editor Simulation:** With the SDK define enabled, play mode walks the whole ad flow (initialise → consent → load → show → reward → close → reload → retry) without a device.

---

## Installation

### Unity Package Manager

1. Open your Unity project.
2. Go to **Window > Package Manager**.
3. Click the **`+`** icon and select **Add package from git URL...**
4. Paste the repository URL:
```bash
https://github.com/makasdev/EasyAdMob.git

```


5. Click **Add**.

To follow a specific release rather than the tip of `main`, append a tag:

```bash
https://github.com/makasdev/EasyAdMob.git#v1.0.2
```

Branch URLs (like the bare one above) are cached at the commit they resolved to and
are **not** re-fetched when new upstream commits land — Unity only re-resolves them
when the package is removed and re-added. Pinning to a tag makes every update
deliberate: bump the tag, resolve again, done.
---

## Editor Setup

Open the Setup Wizard via **Tools > EasyAdMob > Setup Wizard**, then work through the four steps:

1. **Dependencies & Symbols** — Click **Download & Install Google Mobile Ads** to automatically fetch the SDK, then add the required scripting define symbol if prompted.
2. **Android SDK Architecture** — Optionally switch to Google's **Next-Gen Android SDK** with one click. The wizard shows which architecture is currently active; switching requires Android API level 24+.
3. **App & Ad Unit IDs** — Enter your real App/Ad Unit IDs, or click **Fill Test IDs** to populate Google's official test units. Fields you haven't customized show as grayed-out test ID placeholders; anything you type is validated against AdMob's real ID format before you can apply it. Click **Apply IDs to Project & Scene** to write your IDs into the project settings and every `AdManager` across every scene in your Build Settings — this also keeps the Gradle build pre-processor and kotlinx.coroutines packaging options enabled.
4. **Scene Setup** — Click **Create [AdManager] in Active Scene** to drop a configured `AdManager` into your current scene, or **Generate Showcase Demo Scene** to build a standalone scene with pre-wired buttons for every ad format.

If you have unsaved changes open when applying IDs across scenes, the wizard will offer to save and continue in one click.

---

## Quick Usage Example

Readiness is checked internally, so you can call `Show...Ad` directly — no need to check `IsRewardedAdReady()` first:

```csharp
using UnityEngine;
using EasyAdMob;

public class ShopController : MonoBehaviour
{
    public void OnWatchRewardAd()
    {
        AdManager.Instance.ShowRewardedAd(() =>
        {
            // Reward code executes here on success
            Debug.Log("Granted 100 Gold Coins!");
        });
    }
}
```

### Handling a missing ad

Every `Show...Ad` method also accepts an optional `onAdUnavailable` callback, in case you want to react when nothing was loaded yet (for a format that is still enabled, a fresh load is queued automatically either way, so a later attempt is more likely to succeed without you doing anything extra — but see [Per-format Load Toggles](#per-format-load-toggles) below: a format whose toggle is off never gets a load):

```csharp
AdManager.Instance.ShowRewardedAd(
    onRewardSuccess: () => Debug.Log("Granted 100 Gold Coins!"),
    onAdUnavailable: () => Debug.Log("No rewarded ad ready yet - try again in a moment."));

AdManager.Instance.ShowInterstitialAd(
    onAdUnavailable: () => Debug.Log("No interstitial ready. Loading one for next time."));

AdManager.Instance.ShowRewardedInterstitialAd(
    onRewardSuccess: () => Debug.Log("Granted bonus reward!"),
    onAdUnavailable: () => Debug.Log("No rewarded interstitial ready. Loading one for next time."));
```

### Checking readiness ahead of time

`IsRewardedAdReady()`, `IsRewardedInterstitialAdReady()`, `IsInterstitialAdReady()`, and `IsBannerAdReady()` remain public for cases where you want to know in advance — for example, to gray out a "Watch Ad" button while nothing is loaded:

```csharp
watchAdButton.interactable = AdManager.Instance.IsRewardedAdReady();
```

### Banners

Banners work a little differently since loading is asynchronous — there's nothing to show the instant you ask for it, so `ShowBannerAd()` starts a load and calls `onAdUnavailable` if nothing was ready yet, rather than showing anything immediately:

```csharp
AdManager.Instance.ShowBannerAd(onAdUnavailable: () => Debug.Log("Banner not loaded yet."));

// Or check first, e.g. before deciding to reserve screen space for it:
if (AdManager.Instance.IsBannerAdReady())
{
    AdManager.Instance.ShowBannerAd();
}
```

---

## Per-format Load Toggles

Each ad format has its own serialized switch on the `AdManager` component. The standard rewarded format has no toggle — it has always been loaded unconditionally at startup, and it still is.

| Field | Header | Default | Effect when **off** |
| --- | --- | --- | --- |
| `loadBannerOnStart` | Banner Settings | `false` | No banner is loaded at startup. `ShowBannerAd()` fires `onAdUnavailable` and does **not** start a load. |
| `loadInterstitialOnStart` | Interstitial Settings | `false` | No interstitial is loaded at startup. `ShowInterstitialAd()` fires `onAdUnavailable` and does **not** start a load. |
| `loadRewardedInterstitialOnStart` | Rewarded Interstitial Settings | `false` | No rewarded interstitial is loaded at startup. `ShowRewardedInterstitialAd()` fires `onAdUnavailable` and does **not** start a load. |
| *(standard rewarded)* | Rewarded Settings | — | Always loaded at startup, so `ShowRewardedAd()` behaves exactly as before. |

Turn a toggle **on** to have that format loaded and kept warm automatically. Leave it **off** and the format costs nothing: it is never requested at startup, it is never retried after a failure, and any `Show...Ad()` call to it comes straight back through `onAdUnavailable` (and `onRewardSuccess` never fires for the rewarded variants — there is no ad to earn it from).

Every `Load...Ad()` stays public, so a manual preload always overrides a disabled toggle: call `LoadInterstitialAd()` yourself, wait for `OnInterstitialAdLoaded`, and `ShowInterstitialAd()` will show it. The readiness check is deliberately evaluated before the toggle, so an ad that `Is...AdReady()` reports as loaded is always an ad that can be shown.

Example — a game that only wants rewarded ads (this is exactly what the showcase scene ships with):

```csharp
// Inspector: loadBannerOnStart = false, loadInterstitialOnStart = false,
//            loadRewardedInterstitialOnStart = false.
// Start() therefore only loads the standard rewarded ad:
AdManager.Instance.ShowRewardedAd(
    onRewardSuccess: () => GrantCoins(100),
    onAdUnavailable: () => Debug.Log("Rewarded ad still loading."));
```

---

## Ad Unit Waterfalls (All Four Formats)

A single ad unit can go dry for a slice of your players, and one unit means every request is a coin flip on it filling. Rather than betting on one, `AdManager` walks an **ordered chain** of ad units, highest floor price first — and every format has one now: **banner, interstitial, rewarded and rewarded interstitial**.

Each format's chain sits behind its own **Use a waterfall of ad units** checkbox in the `AdManager` inspector, **off by default**:

* **Checkbox off** — the format uses its original single unit id (`bannerAdUnitId`, `interstitialAdUnitId`, `rewardedAdUnitId`, `rewardedInterstitialAdUnitId`). That is the behaviour the package has always had, and nothing else about the format changes.
* **Checkbox on** — the format uses its chain instead (`bannerAdUnitIds`, `interstitialAdUnitIds`, `rewardedAdUnitIds`, `rewardedInterstitialAdUnitIds`), and that single unit id is **greyed out** in the Inspector, because it is not what the runtime is reading while the chain is on. It is still shown and still saved, so the value is there untouched when you switch the checkbox back off.

The rewarded format has one extra option on top of this, described in [Preloading every unit](#preloading-every-unit) below. It is off by default too, and with it off the rewarded format behaves exactly as described on this page.

Within a chain, the walk is:

* The **first** entry is your best-priced unit — put your highest floor price there.
* An entry is only requested when the one **above it failed to load**. The first entry is always the first thing tried; every lower entry exists to catch the ones above it.
* Each entry further down should be a progressively cheaper catch-all.
* Blank entries are allowed and saved, but they are skipped at runtime.
* **Every new attempt starts from the unit that last filled**, not from the top. The runtime remembers which unit of the chain it is on and picks the walk back up there, instead of walking a unit it already knows is dry again. The next cycle only rewinds to the top once the whole chain has been exhausted — every unit in it failed to load — which is also the only point at which the exponential backoff applies.

That last rule is the trade-off: while a cheaper unit keeps filling, you stop chasing the best-priced one. The chain parks on the unit that last worked rather than walking a unit it already knows is dry again, because that costs a request and more latency every time — and a request that comes back empty only buys you the chance to ask a cheaper unit anyway. Park the best price at the top, keep the chain short, and the waterfall is cheap insurance.

The package cannot read eCPM. The order is nothing more than **your own ranking** of your ad units by floor price, set in the AdMob dashboard. The package trusts the order you give it and is not smart about it — if the chain is wrong it will faithfully try the wrong units in the wrong order.

A worked example, in priority order (shown for the rewarded format; the other three formats work identically):

```csharp
// Inspector: AdManager -> Rewarded Settings
//            "Use a waterfall of ad units" = on
//            Rewarded Ad Units (waterfall)
//   [0] "ca-app-pub-XXXXXXXXXXXXXXXX/1111111111"  // highest floor price, tried first
//   [1] "ca-app-pub-XXXXXXXXXXXXXXXX/2222222222"  // medium floor price
//   [2] "ca-app-pub-XXXXXXXXXXXXXXXX/3333333333"  // catch-all, tried last
```

The chain is exhausted only when the **last** unit fails to load. Only then does the exponential backoff apply — a three-unit waterfall does **not** pay the backoff three times.

**Serialized fields:** `bannerAdUnitIds`, `interstitialAdUnitIds`, `rewardedAdUnitIds` and `rewardedInterstitialAdUnitIds` — an ordered `string[]` per format on the `AdManager` component, each rendered as a drag-to-reorder list by this package's `AdManagerEditor`, so the order you see in the Inspector is the order the code uses. A chain only takes effect while its format's **Use a waterfall of ad units** checkbox is on. Blank entries are allowed and saved, but they are skipped at runtime.

One honest caveat: every fallback costs its own request, so a chain of two or three units is cheap insurance while a ten-unit one burns requests before it ever finds a fill. If you have server-side mediation available, **AdMob Mediation** does this properly — it compares eCPM across networks on Google's servers instead of on the device — and is the better tool whenever you can use it.

### Preloading every unit

A waterfall answers "which unit should be asked next?". Preloading answers a different question — "which units are already sitting there, ready?" — and it is a **separate mode for the rewarded format only**, off by default. With it off, the rewarded format behaves exactly as described above: one ad, and the **Use a waterfall of ad units** checkbox deciding single unit versus walk-the-chain.

Tick **Preload all rewarded units** (`preloadAllRewardedUnits`, header `Rewarded Settings`, default `false`) and the rewarded format switches to a cache of its own:

* **Load once, keep warm.** At start-up every unit in `rewardedAdUnitIds` loads — each one its own request, each one on its own retry.
* **Show the best one that is ready.** `ShowRewardedAd()` shows the **first unit in the list that is ready**, so your highest-floor unit gets the impression whenever it can fill. There is no walk to make and nothing to wait for.
* **`IsRewardedAdReady()` is true if *any* unit is ready.**
* **A dead unit is nobody else's problem.** A unit that fails keeps retrying on its own ladder — `2s → 5s → 15s → 60s`, then the delay doubling up to `rewardedRetryMaxBackoffSeconds` (default `900`) — while the rest of the list carries on unaffected. Set `rewardedGiveUpAfterFailures` (default `0`, i.e. never give up) and a unit that fails that many times in a row stops retrying entirely.
* **Only the unit that was used reloads.** After a watched impression the unit that served it reloads and the unused ones are left alone. That is the cheap path: reloading every unit after each watch would cost one request per unit per impression — three units, three requests — instead of the one that reloading only the used unit costs.
* **Unused units refresh themselves.** A loaded rewarded ad is only good for about an hour, so a unit whose ad has been sitting ready longer than `rewardedAdExpirySeconds` (default `3600`) quietly reloads itself, one unit at a time.

In the Inspector, preloading also **greys out** both `rewardedAdUnitId` and the **Use a waterfall of ad units** checkbox: the list is what the format resolves to now. Both stay visible and still save, exactly as they do for the waterfall.

That hour is not a number this package invented. Google's own [Unity rewarded-ads documentation](https://developers.google.com/admob/unity/rewarded) suggests using ad load calls "to build up a cache of preloaded ads before you intend to show them, so that ads can be shown with zero latency when needed", and goes on: "ads expire after an hour, you should clear this cache and reload with new ads every hour". `rewardedAdExpirySeconds` is that guidance made configurable, not an interval the package picked for itself.

The one honest warning: preloading means more requests, and a unit whose floor price is set above what advertisers actually pay for your players will never fill. Such a unit becomes a slow request generator — the ladder caps it at roughly four requests an hour — and `rewardedGiveUpAfterFailures` is the switch that stops it entirely. Order the list by how likely each unit is to fill *for your players*, keep it short, and only put floors you have actually seen paid.

### The Inspector is drawn by the package

`AdManager`'s Inspector is drawn entirely by this package's `AdManagerEditor` — `DrawDefaultInspector` is not used anywhere — so the field order and grouping you see are the package's own (Banner Settings, Interstitial Settings, Rewarded Settings, Rewarded Interstitial Settings, Privacy & Consent, Retry & Expiry, Editor Simulation), not Unity's default serialization order. That is what lets a single ad unit id be greyed out while its format's chain is in use — and lets the rewarded single unit id and its waterfall checkbox grey out together while every unit is being preloaded instead — and what lets the simulation knobs sit behind a **Show simulation settings** checkbox (on by default, so a prefab still carries them between projects) instead of always being on screen. The chains are also deliberately left alone when several `AdManager`s are selected at once: reordering one chain against several different chains would silently clobber the shorter ones, so the list collapses to a note and every other row stays editable across the selection.

---

## Retry with Exponential Backoff

If a load fails, the format's slot stays empty and a retry is scheduled with an exponential backoff of **2s → 5s → 15s → 60s**, then held at 60s for as long as the device keeps failing:

* Each failure logs **one** `Debug.LogWarning` with the SDK's own `error.GetMessage()`. Retries are not logged again, so an offline device produces a single warning per attempt rather than a warning every 60 seconds.
* There is never more than one pending retry per format, and a retry that fires while the format is already loaded is skipped.
* The backoff **rewinds to the 2s step** whenever an explicit load happens: at startup, after an ad is shown and closed, and on every manual `Load...Ad()` call — so a fresh request always gets the first step back instead of inheriting whatever hour-long wait an earlier outage reached.
* Retries are tied to the same `MonoBehaviour` as the singleton, so they survive scene loads, and everything is stopped in `OnDestroy`.
* A format whose `Load...OnStart` toggle is off is never retried — see above.

The rewarded format is the only one that can hold several units at once, so it is the only one with these knobs. In the waterfall mode a unit that fails simply falls through to the next one (see above); the per-unit ladder belongs to the **Preload all rewarded units** mode, where every unit is a load of its own and each one climbs the ladder on its own — `2s → 5s → 15s → 60s`, then doubling up to the maximum.

They live under the **Retry & Expiry** header in the Inspector (`rewardedAdExpirySeconds` is only drawn there while preloading is on, because it does nothing otherwise):

| Field | Default | Description |
| --- | --- | --- |
| `preloadAllRewardedUnits` | `false` | Off by default. On, every unit in `rewardedAdUnitIds` loads at start-up and is kept warm; a tap shows the first ready unit, only the unit that was used reloads after a watch, and an unused unit refreshes itself when its ad expires. Off, the rewarded format behaves exactly as before. |
| `rewardedAdExpirySeconds` | `3600` | How long a loaded rewarded ad stays showable before it refreshes itself, while preloading is on. |
| `rewardedRetryMaxBackoffSeconds` | `900` | The ceiling of the per-unit retry ladder: 2s, 5s, 15s, 60s, then doubling up to this value. |
| `rewardedGiveUpAfterFailures` | `0` | How many failures in a row it takes before that unit stops retrying entirely. `0` means never give up. |

---

## Privacy & Consent (UMP)

Set **`useConsentForm`** (header: `Privacy & Consent`, default `false`) to `true` to have `AdManager` gather Google's UMP consent before the SDK initializes:

1. `ConsentInformation.Update(...)` runs first. A consent error is logged as a warning and then **ignored** — ads are never blocked on a consent error.
2. If consent is required (`ConsentStatus.Required`, or `PrivacyOptionsRequirementStatus.Required`), `ConsentForm.LoadAndShowConsentFormIfRequired(...)` is loaded and shown, and `Start` waits for it to be dismissed.
3. Only then is `MobileAds.Initialize` called and the first `AdRequest` fired. If `ConsentInformation.CanRequestAds()` is still false, loading is skipped with a warning instead of firing requests without consent — the formats simply stay empty until the next launch, by which point consent has been granted.

Leave it `false` (the default) and nothing UMP-related runs at all, which keeps existing projects behaving exactly as they did before.

In the Editor the flow is simulated and consent is treated as `NotRequired`, so it is never gated (there is no UMP implementation for a device you don't have).

---

## Rewards Survive the App Being Killed Mid-Ad

The reward callback fires while the ad is still on screen, but the reward is only *paid* when the ad closes. That leaves a gap — if the app is suspended, backgrounded or force-closed in between, the player watched an ad and got nothing. To close it, the reward is parked in `PlayerPrefs` the moment it is earned:

| PlayerPrefs key | Written | Value |
| --- | --- | --- |
| `EasyAdMob.PendingReward` | Inside the SDK reward callback, with `PlayerPrefs.Save()` | `"Rewarded"` or `"RewardedInterstitial"` |

The exact semantics:

* **Write:** the key is set (and saved) inside the reward callback of `ShowRewardedAd` / `ShowRewardedInterstitialAd`, i.e. while the ad is still on screen. This is deliberately the earliest possible moment, so nothing that happens afterwards can lose the reward.
* **Clear:** when the ad closes **and** a reward was earned, the caller's `onRewardSuccess` is invoked first and *then* the key is deleted and saved. The order matters — clearing any earlier could drop the reward if the app went away mid-callback, and clearing immediately after keeps the "paid twice" window down to the handful of instructions between the two calls.
* **Recover:** at startup — before a single ad load is issued, so a reload can't race it — `AdManager` checks the key. If it is set, it deletes and saves it, logs a warning that a reward was earned last session but never paid out, and raises **`OnPendingRewardRecovered`** exactly once per launch. Subscribe to pay it out again.

```csharp
using EasyAdMob;

public class RewardRecovery : MonoBehaviour
{
    private void OnEnable() => AdManager.OnPendingRewardRecovered += GrantPendingReward;
    private void OnDisable() => AdManager.OnPendingRewardRecovered -= GrantPendingReward;

    private void GrantPendingReward()
    {
        // The player watched a rewarded ad in a previous session but the app was
        // closed before the ad's close handler could settle it. Pay them now.
        GrantCoins(100);
    }
}
```

The marker behaves identically on the real platform and in the Editor simulation, so you can exercise the whole kill/recover cycle by leaving play mode while a simulated rewarded ad is on screen.

---

## Editor Simulation

When `EASY_ADMOB_GOOGLE_MOBILE_ADS` is defined **and** you are in the Editor, `AdManager` runs a simulated backend instead of the real SDK — no device, Android build or `GoogleMobileAds.Android.dll` needed. Entering play mode walks the entire flow: consent (treated as not required) → initialize → load → readiness → show → reward → close → reload → retry. Only the Google Mobile Ads *calls* are simulated; retry/backoff, consent gating, the pending-reward marker, events, public API and readiness checks are the exact same code the real platform runs.

The simulation reproduces the real SDK's timing semantics, including that the reward callback fires **before** the full-screen ad closes (which is the behaviour the pending-reward design relies on). Simulation steps are logged with an `[EasyAdMob] Editor simulation: ...` prefix so they are easy to spot in the console.

Three serialized knobs live under the `Editor Simulation` header (they are ignored on device builds), behind the **Show simulation settings** checkbox (`showEditorSimulationSettings`, on by default) so they stay folded away until you want them:

| Field | Default | Description |
| --- | --- | --- |
| `simulatedLoadDelay` | `0.5` | How long a simulated load takes before `On...AdLoaded` fires. |
| `simulatedLoadFailureRate` | `0` | Chance a simulated load fails instead (0–1). Default `0` so runs are deterministic; raise it to exercise the failure path and the backoff retry. |
| `simulatedAdDuration` | `2` | How long a simulated fullscreen ad stays on screen. The reward callback fires part-way through, the close part-way after that. |

`CanShowAd()` in the simulation returns `true` only while the simulated ad is loaded, and a shown ad is consumed exactly like a real one — so `IsRewardedAdReady()` flips back to `false` the moment you call `ShowRewardedAd()`. Banner show/hide works too.

The simulation only activates when the define is set for the **Editor** target. Without it you get the usual "Google Mobile Ads SDK is missing or `EASY_ADMOB_GOOGLE_MOBILE_ADS` symbol is not defined." warning and every `Show...Ad` reports back through `onAdUnavailable`.

**Testing the waterfall in the Editor.** `simulatedLoadFailureRate` fails *every* unit, so it can never demonstrate "unit 1 dry, fall through to unit 2". To exercise the fallback chain, put the substring **`FAIL`** in the ad unit id you want to stay dry (any case, anywhere in the string) — that unit fails, the chain falls through to the next one, and the real waterfall logic runs unchanged. With every unit in the chain failing that way, the exponential backoff kicks in exactly as it would on a device.

```csharp
// AdManager -> Rewarded Settings -> Rewarded Ad Units (waterfall)
[0] "ca-app-pub-XXXXXXXXXXXXXXXX/1111111111"           // fills, gets the impression
[1] "ca-app-pub-XXXXXXXXXXXXXXXX/2222222222FAIL"        // dry, chain falls through from it
```

The marker is only ever *matched*, never rewritten — a marked unit still occupies its place in the chain and burns its own request, so the path exercised is the real one. It exists only inside `SimulatedAdPlatform`, so a device build and the real SDK path can never see it. **A real ad unit id must never contain this substring.**

---

## Full API Reference

Everything below is called as `AdManager.Instance.MethodName(...)`.

### Banner

| Member | Description |
| --- | --- |
| `void LoadBannerAd()` | Loads (or reloads) a banner ad in the background, requesting `bannerAdUnitId` — or walking the `bannerAdUnitIds` chain when **Use a waterfall of ad units** is on. Called automatically on start only if `loadBannerOnStart` is on, but safe to call manually to pre-load early (which also overrides a disabled toggle). |
| `bool IsBannerAdReady()` | Returns `true` if a banner has finished loading and is ready to show. |
| `void ShowBannerAd(Action onAdUnavailable = null)` | Shows the loaded banner. If nothing is loaded and `loadBannerOnStart` is on, starts loading one, invokes `onAdUnavailable` if provided, and does not show anything this call. If `loadBannerOnStart` is off and nothing has been loaded manually, only `onAdUnavailable` is invoked. |
| `void HideBannerAd()` | Hides the banner without destroying it — it can be shown again later with `ShowBannerAd()`. |
| `void DestroyBannerAd()` | Destroys the current banner entirely. Call `LoadBannerAd()` again to create a new one. |
| `static event Action OnBannerAdLoaded` | Fires whenever a new banner finishes loading and becomes available — subscribe instead of polling `IsBannerAdReady()` if you want to react the moment it's ready (e.g. to fade it in). |

### Interstitial

| Member | Description |
| --- | --- |
| `void LoadInterstitialAd()` | Loads (or reloads) an interstitial ad in the background, requesting `interstitialAdUnitId` — or walking the `interstitialAdUnitIds` chain when **Use a waterfall of ad units** is on. Called automatically on start and after each show if `loadInterstitialOnStart` is on, but safe to call manually. |
| `bool IsInterstitialAdReady()` | Returns `true` if an interstitial is loaded and ready to show. |
| `void ShowInterstitialAd(Action onAdUnavailable = null)` | Shows the interstitial if ready. If not, starts loading one and invokes `onAdUnavailable` if provided — unless `loadInterstitialOnStart` is off and nothing has been loaded manually, in which case only `onAdUnavailable` is invoked. |
| `static event Action OnInterstitialAdLoaded` | Fires whenever a new interstitial finishes loading and becomes available. |

### Rewarded

| Member | Description |
| --- | --- |
| `void LoadRewardedAd()` | Loads (or reloads) a rewarded ad in the background, requesting `rewardedAdUnitId` — or walking the `rewardedAdUnitIds` chain top-down — when **Use a waterfall of ad units** is on. With **Preload all rewarded units** on instead, it requests from the `rewardedAdUnitIds` list — at start-up, every unit in it — and the single `rewardedAdUnitId` is not used. Called automatically on start and after each show, but safe to call manually. |
| `bool IsRewardedAdReady()` | Returns `true` if a rewarded ad is loaded and ready to show — with **Preload all rewarded units** on, that means *any* unit in the list is ready. |
| `void ShowRewardedAd(Action onRewardSuccess, Action onAdUnavailable = null)` | Shows the rewarded ad if ready — the first unit in the list that is ready, when preloading — and invokes `onRewardSuccess` once the player has earned the reward **and** closed the ad. If not ready, invokes `onAdUnavailable` instead and starts loading a new one. |
| `static event Action OnRewardedAdLoaded` | Fires whenever a new rewarded ad finishes loading and becomes available — subscribe to this if you want to react to ad availability changing anywhere in your codebase, rather than polling `IsRewardedAdReady()`. |

### Rewarded Interstitial

| Member | Description |
| --- | --- |
| `void LoadRewardedInterstitialAd()` | Loads (or reloads) a rewarded interstitial ad in the background, requesting `rewardedInterstitialAdUnitId` — or walking the `rewardedInterstitialAdUnitIds` chain when **Use a waterfall of ad units** is on. Called automatically on start and after each show if `loadRewardedInterstitialOnStart` is on, but safe to call manually. |
| `bool IsRewardedInterstitialAdReady()` | Returns `true` if a rewarded interstitial is loaded and ready to show. |
| `void ShowRewardedInterstitialAd(Action onRewardSuccess, Action onAdUnavailable = null)` | Shows the ad if ready and invokes `onRewardSuccess` once the player has earned the reward **and** closed the ad. If not ready, invokes `onAdUnavailable` instead and starts loading a new one — unless `loadRewardedInterstitialOnStart` is off and nothing has been loaded manually, in which case only `onAdUnavailable` is invoked. |
| `void ShowRewardedInterstitialAd()` | Convenience overload — same as above with no callbacks, for cases where you don't need to know the outcome. |
| `static event Action OnRewardedInterstitialAdLoaded` | Fires whenever a new rewarded interstitial finishes loading and becomes available. |

### General

| Member | Description |
| --- | --- |
| `static AdManager Instance` | The singleton instance, available anywhere after the `AdManager` GameObject has run `Awake()`. Always use this instead of tracking your own reference. |
| `static event Action OnAdOpening` / `OnAdClosed` | Fired whenever any fullscreen ad (rewarded, interstitial, rewarded interstitial) opens or closes — subscribe to pause/resume background music or timers while the ad is on screen. |
| `static event Action OnPendingRewardRecovered` | Fired at most once per launch, during `Start`, before any ad load is issued, when the previous session earned a rewarded-ad reward but was killed before the close handler could settle it. Subscribe to pay the reward out again — see the section above for the exact kill/recover semantics. |

**Notes on rewards:** the reward callback fires only after the ad has actually closed, not the moment the reward is technically earned — this avoids granting rewards, or changing game state, while the ad is still on screen. **Notes on failures:** every `Load...Ad` and `Show...Ad` method logs a warning with the underlying error message if something goes wrong (failed to load, failed to display), and automatically retries with exponential backoff — you generally don't need to write your own retry logic.

---

## License

Licensed under the **EasyAdMob Licence v1.0** — a bespoke licence written for this
package. See [`LICENSE`](LICENSE) for the full legal code.

**In plain terms:**

* **Use it in your game — including commercial games — freely.** Bundle it, ship it,
  and earn money from your game with no credit in the game itself and no obligation
  on your own code.
* **Don't make money off the package itself.** Reselling, re-publishing it as a paid
  asset, bundling it into a paid tool, or paywalling access to it are all forbidden.
* **Credit survives forking.** If you fork, modify or redistribute the package, you
  must credit **Faris Makaš (makasDev)** and link back to this repository — the same
  attribution the previous licence required.

The distinction the licence turns on is the difference between a **Game** (finished
content for players, which may be monetised freely) and the **Package** (the tool
itself, which may not). `LICENSE` §7.2 explicitly rejects any reading that would
treat a Game as a derivative or impose credit or share-alike on it.

Earlier revisions of this repository shipped under CC BY-NC-SA 4.0; that licence's
non-commercial clause is what this replaces. See `LICENSE` §7.7 for how the two
overlap.