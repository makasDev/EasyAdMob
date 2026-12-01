#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace EasyAdMob.Editor
{
    /// <summary>
    /// Inspector for <see cref="AdManager"/>. Every row is drawn by hand - no
    /// <c>DrawDefaultInspector</c> - because the rows that need conditional treatment sit in
    /// the middle of the component's own ordering, and because a field the runtime is *not*
    /// using right now (a single ad unit id while that format's waterfall is switched on, or
    /// while every unit is being preloaded) has to be visibly greyed out rather than just
    /// omitted.
    ///
    /// All data access goes through <see cref="SerializedProperty"/>; no field of AdManager is
    /// read or written directly, and the field definitions stay in Runtime/AdManager.cs. Every
    /// property is looked up by name, so a renamed or removed field on the runtime side
    /// degrades to "that one row is missing" (and a console warning) instead of a compile error
    /// or a hard crash.
    /// </summary>
    // Fully qualified: inside namespace EasyAdMob.Editor the bare name "Editor" resolves
    // to this namespace rather than to the UnityEditor.Editor type, which is a compile
    // error rather than a warning.
    [CustomEditor(typeof(AdManager))]
    [CanEditMultipleObjects] // the plain rows are safe multi-edited; the reorderable chains are gated on targets.Length == 1 below
    public class AdManagerEditor : UnityEditor.Editor
    {
        // ===================== SERIALIZED PROPERTY NAMES =====================
        // Must stay in sync with the [SerializeField] field names on AdManager. These are the
        // only thing this file knows about the component it draws.

        // Banner
        private const string BannerAdUnitIdPropertyName = "bannerAdUnitId";
        private const string BannerPositionPropertyName = "bannerPosition";
        private const string LoadBannerOnStartPropertyName = "loadBannerOnStart";
        private const string UseBannerWaterfallPropertyName = "useBannerWaterfall";
        private const string BannerChainPropertyName = "bannerAdUnitIds";

        // Interstitial
        private const string InterstitialAdUnitIdPropertyName = "interstitialAdUnitId";
        private const string LoadInterstitialOnStartPropertyName = "loadInterstitialOnStart";
        private const string UseInterstitialWaterfallPropertyName = "useInterstitialWaterfall";
        private const string InterstitialChainPropertyName = "interstitialAdUnitIds";

        // Rewarded
        private const string RewardedAdUnitIdPropertyName = "rewardedAdUnitId";
        private const string UseRewardedWaterfallPropertyName = "useRewardedWaterfall";
        private const string RewardedChainPropertyName = "rewardedAdUnitIds";

        // Rewarded, preloading mode: off by default, and when off the format behaves exactly
        // as it always did (the two rows below are the only difference).
        private const string PreloadAllRewardedUnitsPropertyName = "preloadAllRewardedUnits";
        private const string RewardedAdExpirySecondsPropertyName = "rewardedAdExpirySeconds";

        // Rewarded retry/expiry tuning, drawn under their own "Retry & Expiry" header.
        private const string RewardedRetryMaxBackoffSecondsPropertyName = "rewardedRetryMaxBackoffSeconds";
        private const string RewardedGiveUpAfterFailuresPropertyName = "rewardedGiveUpAfterFailures";

        // Rewarded interstitial
        private const string RewardedInterstitialAdUnitIdPropertyName = "rewardedInterstitialAdUnitId";
        private const string LoadRewardedInterstitialOnStartPropertyName = "loadRewardedInterstitialOnStart";
        private const string UseRewardedInterstitialWaterfallPropertyName = "useRewardedInterstitialWaterfall";
        private const string RewardedInterstitialChainPropertyName = "rewardedInterstitialAdUnitIds";

        // Consent
        private const string UseConsentFormPropertyName = "useConsentForm";

        // Editor simulation
        private const string ShowEditorSimulationSettingsPropertyName = "showEditorSimulationSettings";
        private const string SimulatedLoadDelayPropertyName = "simulatedLoadDelay";
        private const string SimulatedLoadFailureRatePropertyName = "simulatedLoadFailureRate";
        private const string SimulatedAdDurationPropertyName = "simulatedAdDuration";

        // Row labels for the ordered chains. Deliberately short - the reorderable list header clips.
        private const string BannerChainHeader = "Banner Ad Units (waterfall)";
        private const string InterstitialChainHeader = "Interstitial Ad Units (waterfall)";
        private const string RewardedChainHeader = "Rewarded Ad Units (waterfall)";
        private const string RewardedInterstitialChainHeader = "Rewarded Interstitial Ad Units (waterfall)";

        // The chain semantics, in one line, drawn above every list.
        private const string WaterfallExplanation =
            "Ad units are requested top to bottom; a lower entry is only requested when the one above it failed to load; " +
            "every new attempt starts from the unit that last filled. Blank entries are allowed and skipped.";

        // Drawn under the rewarded chain while preloading is on: each unit is a load of its own
        // there, so one dry unit is not the others' problem.
        private const string RewardedPreloadChainNote =
            "With 'Preload All Rewarded Units' on, every unit is its own load with its own retry, so a unit that " +
            "never fills never blocks the rest of the list.";

        // What the preloading mode does, stated plainly under its own checkbox.
        private const string RewardedPreloadExplanation =
            "Every unit in the list above loads at start-up and is kept warm. A tap shows the FIRST unit in the " +
            "list that is ready, so your highest-floor unit gets the impression whenever it can fill, and " +
            "IsRewardedAdReady() is true as soon as ANY unit is ready.\n" +
            "A unit that fails keeps retrying on its own, independently, so one dead unit never blocks the others. " +
            "After a watched ad, only the unit that was used reloads - the unused ones are left alone until they " +
            "expire and refresh themselves. Off, this whole block is inert and the format behaves exactly as before.";

        // Drawn under the expiry field, which only exists while preloading is on.
        private const string RewardedExpiryExplanation =
            "How long a loaded ad stays showable before it refreshes itself. Ads are only good for about an hour, " +
            "so a unit whose ad has been sitting ready longer than this quietly reloads itself - that one unit, and " +
            "nothing else.";

        // Drawn once under the retry/expiry knobs.
        private const string RetryLadderExplanation =
            "A rewarded unit that fails to load retries on its own: 2s, 5s, 15s, 60s, then the delay doubles up to " +
            "'Rewarded Retry Max Backoff Seconds' (900 by default). 'Give Up After Failures' = 0 means never give up; " +
            "any higher number stops retrying that unit entirely once it has failed that many times in a row.";

        // Everything this editor draws. A serialized property on AdManager that is not in here
        // and not in IntentionallyHiddenPropertyNames is reported by the safety net below.
        private static readonly HashSet<string> DrawnPropertyNames = new HashSet<string>
        {
            // Banner
            BannerAdUnitIdPropertyName,
            BannerPositionPropertyName,
            LoadBannerOnStartPropertyName,
            UseBannerWaterfallPropertyName,
            BannerChainPropertyName,

            // Interstitial
            InterstitialAdUnitIdPropertyName,
            LoadInterstitialOnStartPropertyName,
            UseInterstitialWaterfallPropertyName,
            InterstitialChainPropertyName,

            // Rewarded
            RewardedAdUnitIdPropertyName,
            UseRewardedWaterfallPropertyName,
            RewardedChainPropertyName,
            PreloadAllRewardedUnitsPropertyName,
            RewardedAdExpirySecondsPropertyName,
            RewardedRetryMaxBackoffSecondsPropertyName,
            RewardedGiveUpAfterFailuresPropertyName,

            // Rewarded interstitial
            RewardedInterstitialAdUnitIdPropertyName,
            LoadRewardedInterstitialOnStartPropertyName,
            UseRewardedInterstitialWaterfallPropertyName,
            RewardedInterstitialChainPropertyName,

            // Consent
            UseConsentFormPropertyName,

            // Editor simulation
            ShowEditorSimulationSettingsPropertyName,
            SimulatedLoadDelayPropertyName,
            SimulatedLoadFailureRatePropertyName,
            SimulatedAdDurationPropertyName
        };

        // Serialized on the component, deliberately never drawn: the migration source that
        // records which single ad unit id was promoted into the chains. Pure migration
        // plumbing, and [HideInInspector] on the runtime side.
        private static readonly HashSet<string> IntentionallyHiddenPropertyNames = new HashSet<string>
        {
            "adUnitMigrationSources"
        };

        // Cached across OnInspectorGUI passes: a ReorderableList rebuilt on every pass loses
        // the drag that is currently in progress, so reordering never lands.
        private readonly Dictionary<string, ReorderableList> adUnitChainLists = new Dictionary<string, ReorderableList>();

        // Guard the missing-property warnings so they are logged once per inspector, not on
        // every repaint. Re-armed in OnEnable.
        private bool loggedMissingProperty;
        private bool loggedMissingChain;

        private void OnEnable()
        {
            // A new inspector instance (new selection, or a fresh editor after a domain reload)
            // starts with a clean cache: a cached list still holds serialized properties bound
            // to the old serialized object.
            adUnitChainLists.Clear();
            loggedMissingProperty = false;
            loggedMissingChain = false;
        }

        public override void OnInspectorGUI()
        {
            // Update before anything is drawn, apply after everything is - without
            // ApplyModifiedProperties the SerializedProperty side of every edit above is
            // silently discarded.
            serializedObject.Update();

            DrawAdFormatSection(
                header: "Banner Settings",
                unitIdPropertyName: BannerAdUnitIdPropertyName,
                loadTogglePropertyName: LoadBannerOnStartPropertyName,
                useWaterfallPropertyName: UseBannerWaterfallPropertyName,
                chainPropertyName: BannerChainPropertyName,
                chainHeader: BannerChainHeader,
                extraUnitRowPropertyName: BannerPositionPropertyName);

            DrawAdFormatSection(
                header: "Interstitial Settings",
                unitIdPropertyName: InterstitialAdUnitIdPropertyName,
                loadTogglePropertyName: LoadInterstitialOnStartPropertyName,
                useWaterfallPropertyName: UseInterstitialWaterfallPropertyName,
                chainPropertyName: InterstitialChainPropertyName,
                chainHeader: InterstitialChainHeader,
                extraUnitRowPropertyName: null);

            // Rewarded is not routed through DrawAdFormatSection: it carries the extra
            // preloading mode, and that mode greys the same two rows the waterfall checkbox
            // does (and reveals the same chain).
            DrawRewardedSection();

            DrawAdFormatSection(
                header: "Rewarded Interstitial Settings",
                unitIdPropertyName: RewardedInterstitialAdUnitIdPropertyName,
                loadTogglePropertyName: LoadRewardedInterstitialOnStartPropertyName,
                useWaterfallPropertyName: UseRewardedInterstitialWaterfallPropertyName,
                chainPropertyName: RewardedInterstitialChainPropertyName,
                chainHeader: RewardedInterstitialChainHeader,
                extraUnitRowPropertyName: null);

            DrawConsentSection();
            DrawRetryAndExpirySection();
            DrawSimulationSection();

            WarnAboutUnhandledProperties();

            serializedObject.ApplyModifiedProperties();
        }

        // ===================== SECTIONS =====================

        /// <summary>
        /// One ad format's block, in drawing order: the header, the single ad unit id, the
        /// format's extra single row (banner position, which exists only when the package is
        /// compiled with the SDK define), the format's load-on-start toggle, the reveal
        /// checkbox for the chain and - only when that checkbox is ticked - the chain itself.
        /// </summary>
        /// <param name="loadTogglePropertyName">Null for a format with no load toggle.</param>
        /// <param name="extraUnitRowPropertyName">
        /// A second row drawn directly under the unit id. Null for every format except banner,
        /// whose position is only serialized when the SDK define is on - and is therefore
        /// skipped entirely, not hard-failed on, when <see cref="SerializedObject.FindProperty"/>
        /// comes back null.
        /// </param>
        private void DrawAdFormatSection(
            string header,
            string unitIdPropertyName,
            string loadTogglePropertyName,
            string useWaterfallPropertyName,
            string chainPropertyName,
            string chainHeader,
            string extraUnitRowPropertyName)
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField(header, EditorStyles.boldLabel);

            SerializedProperty useWaterfall = serializedObject.FindProperty(useWaterfallPropertyName);

            // A missing flag cannot grey anything out: a renamed bool would otherwise leave
            // the single unit id permanently disabled with no way back.
            bool usingWaterfall = useWaterfall != null && useWaterfall.boolValue;

            SerializedProperty unitId = serializedObject.FindProperty(unitIdPropertyName);
            if (unitId != null)
            {
                // Greyed while the chain is on: the runtime is reading the chain, so this id
                // is not what is being used right now. It stays visible (and still saves) so
                // the value is not lost while the checkbox is off again.
                EditorGUI.BeginDisabledGroup(usingWaterfall);
                EditorGUILayout.PropertyField(unitId);
                EditorGUI.EndDisabledGroup();
            }

            if (extraUnitRowPropertyName != null)
            {
                DrawOptionalRow(extraUnitRowPropertyName);
            }

            if (loadTogglePropertyName != null)
            {
                DrawOptionalRow(loadTogglePropertyName);
            }

            if (useWaterfall != null)
            {
                // The reveal checkbox itself: a plain bool row, drawn even when the chain
                // array is missing, so nothing gets unreachable.
                EditorGUILayout.PropertyField(useWaterfall);
            }

            if (usingWaterfall)
            {
                DrawAdUnitChain(chainHeader, chainPropertyName, null);
            }
        }

        /// <summary>
        /// The rewarded block, in drawing order: the single unit id, the waterfall checkbox,
        /// the chain (revealed by either that checkbox or the preloading one), the preloading
        /// checkbox itself, and - only while it is on - the expiry row and its two notes.
        /// </summary>
        private void DrawRewardedSection()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Rewarded Settings", EditorStyles.boldLabel);

            SerializedProperty useWaterfall = serializedObject.FindProperty(UseRewardedWaterfallPropertyName);
            SerializedProperty preloadAll = serializedObject.FindProperty(PreloadAllRewardedUnitsPropertyName);

            // Both readings fall back to false when the field is missing, so a renamed bool can
            // never strand a row greyed out with no way back.
            bool usingWaterfall = useWaterfall != null && useWaterfall.boolValue;
            bool preloading = preloadAll != null && preloadAll.boolValue;

            // Greyed by either mode: with the waterfall on the runtime walks the chain, and
            // with preloading on it keeps every unit in that chain warm. Either way this id is
            // not what a request asks for, but it is still shown and still saved.
            SerializedProperty unitId = serializedObject.FindProperty(RewardedAdUnitIdPropertyName);
            if (unitId != null)
            {
                EditorGUI.BeginDisabledGroup(usingWaterfall || preloading);
                EditorGUILayout.PropertyField(unitId);
                EditorGUI.EndDisabledGroup();
            }

            if (useWaterfall != null)
            {
                // Greyed only while preloading is on: preloading has already decided that the
                // chain is what is used, so this checkbox has nothing left to choose.
                EditorGUI.BeginDisabledGroup(preloading);
                EditorGUILayout.PropertyField(useWaterfall);
                EditorGUI.EndDisabledGroup();
            }

            // Either checkbox reveals the same chain.
            if (usingWaterfall || preloading)
            {
                DrawAdUnitChain(
                    RewardedChainHeader,
                    RewardedChainPropertyName,
                    preloading ? RewardedPreloadChainNote : null);
            }

            // The reveal checkbox itself, always drawn (never greyed) so the mode stays
            // reachable in both directions.
            if (preloadAll != null)
            {
                EditorGUILayout.PropertyField(preloadAll);
            }

            if (!preloading)
            {
                return;
            }

            EditorGUILayout.HelpBox(RewardedPreloadExplanation, MessageType.Info);

            SerializedProperty expiry = serializedObject.FindProperty(RewardedAdExpirySecondsPropertyName);
            if (expiry != null)
            {
                EditorGUILayout.PropertyField(expiry);
                EditorGUILayout.HelpBox(RewardedExpiryExplanation, MessageType.Info);
            }
        }

        private void DrawConsentSection()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Privacy & Consent", EditorStyles.boldLabel);

            DrawOptionalRow(UseConsentFormPropertyName);
        }

        /// <summary>
        /// The rewarded retry ladder's two knobs, plus the one-line summary of what the ladder
        /// does. These rows only ever did anything to the rewarded format, which is the only
        /// one that can hold several units at once.
        /// </summary>
        private void DrawRetryAndExpirySection()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Retry & Expiry", EditorStyles.boldLabel);

            DrawOptionalRow(RewardedRetryMaxBackoffSecondsPropertyName);
            DrawOptionalRow(RewardedGiveUpAfterFailuresPropertyName);

            EditorGUILayout.HelpBox(RetryLadderExplanation, MessageType.Info);
        }

        private void DrawSimulationSection()
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Editor Simulation", EditorStyles.boldLabel);

            SerializedProperty showSimulation = serializedObject.FindProperty(ShowEditorSimulationSettingsPropertyName);
            if (showSimulation != null)
            {
                EditorGUILayout.PropertyField(showSimulation);
            }

            // A missing reveal flag still reveals the knobs: silently hiding them would make
            // fields the runtime still reads unreadable in the Inspector.
            if (showSimulation == null || showSimulation.boolValue)
            {
                DrawOptionalRow(SimulatedLoadDelayPropertyName);
                DrawOptionalRow(SimulatedLoadFailureRatePropertyName);
                DrawOptionalRow(SimulatedAdDurationPropertyName);
            }
        }

        /// <summary>
        /// Draws a single property when it exists on the component, and silently skips it when
        /// it does not - the safety net below reports anything that went missing.
        /// </summary>
        private void DrawOptionalRow(string propertyName)
        {
            SerializedProperty property = serializedObject.FindProperty(propertyName);
            if (property != null)
            {
                EditorGUILayout.PropertyField(property);
            }
        }

        // ===================== ORDERED CHAIN =====================

        /// <summary>
        /// Draws one format's ordered ad unit chain as a drag-to-reorder list: the order of
        /// the list *is* the order the runtime requests in, so a plain "Size / Element 0"
        /// array cannot express it.
        /// </summary>
        /// <param name="additionalExplanation">
        /// Appended to the standard waterfall note, for the one case whose semantics differ
        /// (the rewarded chain while every unit is being preloaded).
        /// </param>
        private void DrawAdUnitChain(string chainHeader, string chainPropertyName, string additionalExplanation)
        {
            SerializedProperty property = serializedObject.FindProperty(chainPropertyName);

            if (property == null || !property.isArray)
            {
                // Not swallowed: the field was renamed, removed or retyped on AdManager, and
                // the inspector would otherwise silently omit a chain the runtime may still
                // be reading.
                if (!loggedMissingChain)
                {
                    loggedMissingChain = true;
                    Debug.LogWarning(
                        "[EasyAdMob] AdManagerEditor: '" + chainPropertyName + "' on AdManager is not a serialized array, " +
                        "so the '" + chainHeader + "' chain is not drawn. The field may have been renamed, removed or retyped.");
                }
                return;
            }

            EditorGUILayout.HelpBox(
                additionalExplanation == null
                    ? WaterfallExplanation
                    : WaterfallExplanation + " " + additionalExplanation,
                MessageType.Info);

            if (targets.Length > 1)
            {
                // The list derives row counts from the selection and cannot reorder mixed
                // values: applying one object's order to the others would silently clobber the
                // shorter chains, so multi-editing leaves the lists alone entirely.
                EditorGUILayout.HelpBox(
                    "Select a single [AdManager] to reorder its '" + chainHeader + "' list - the other fields are still editable across " +
                    "your selection, but reordering several chains at once would silently clobber the shorter ones.",
                    MessageType.Info);
                return;
            }

            GetOrBuildChainList(chainHeader, property).DoLayoutList();
        }

        /// <summary>
        /// Returns the cached reorderable list for this chain, building it on the first pass
        /// that needs it. Cached per inspector, cleared in OnEnable, because a list rebuilt on
        /// every repaint loses its selection and the row currently being dragged.
        /// </summary>
        private ReorderableList GetOrBuildChainList(string chainHeader, SerializedProperty property)
        {
            ReorderableList cached;
            if (adUnitChainLists.TryGetValue(chainHeader, out cached) && cached != null)
            {
                return cached;
            }

            ReorderableList built = BuildAdUnitChainList(chainHeader, property);
            adUnitChainLists[chainHeader] = built;
            return built;
        }

        /// <summary>
        /// Builds the reorderable list bound to the serialized array. The SerializedProperty
        /// constructor is the one UnityEditorInternal.ReorderableList exposes (2019.1 through
        /// Unity 6), so no IList adaptor is needed for a plain string[] field.
        /// </summary>
        private static ReorderableList BuildAdUnitChainList(string chainHeader, SerializedProperty property)
        {
            var list = new ReorderableList(
                property.serializedObject,
                property,
                draggable: true,
                displayHeader: true,
                displayAddButton: true,
                displayRemoveButton: true);

            list.drawHeaderCallback = rect =>
            {
                EditorGUI.LabelField(rect, chainHeader, EditorStyles.boldLabel);
            };

            list.drawElementCallback = (rect, index, isActive, isFocused) =>
            {
                // Always ask the list for its property rather than the one captured at build
                // time: the default add/remove behaviour replaces it, and a stale wrapper
                // would stop resolving rows after the first insert or delete.
                SerializedProperty element = list.serializedProperty.GetArrayElementAtIndex(index);

                // Rows hold a single ad-unit id, so force a one-line box: a taller element rect
                // would let Unity render the string field as a multi-line text area.
                float lineHeight = EditorGUIUtility.singleLineHeight;
                rect.y += Mathf.Max(0f, (rect.height - lineHeight) * 0.5f);
                rect.height = lineHeight;

                // No prefix label in a list row - draw the id field across the whole row.
                float previousLabelWidth = EditorGUIUtility.labelWidth;
                EditorGUIUtility.labelWidth = 1f;
                EditorGUI.PropertyField(rect, element, GUIContent.none);
                EditorGUIUtility.labelWidth = previousLabelWidth;
            };

            return list;
        }

        // ===================== SAFETY NET =====================

        /// <summary>
        /// Walks the component's visible serialized properties and warns once per inspector
        /// about any that this editor does not draw and that are not deliberately hidden. That
        /// is the check that catches a new or renamed field on AdManager that the Inspector
        /// would otherwise drop on the floor silently - the field stays serialized and the
        /// runtime keeps reading it, with nothing to edit it with.
        /// </summary>
        private void WarnAboutUnhandledProperties()
        {
            if (loggedMissingProperty)
            {
                return;
            }

            // NextVisible(true) on the first call is what Unity requires to step onto the first
            // property at all - passing false here throws an "Invalid iteration" assert from
            // the SerializedProperty iterator, once per repaint. It does mean the walk also
            // descends into the chains' elements, which is exactly why the depth check below
            // is load-bearing rather than belt-and-braces: only depth 0 rows are fields of
            // their own.
            var missing = new List<string>();
            SerializedProperty iterator = serializedObject.GetIterator();
            while (iterator.NextVisible(true))
            {
                string name = iterator.name;

                if (iterator.depth != 0)
                {
                    continue; // an element inside one of the chains, not a field of its own
                }

                if (name == "m_Script")
                {
                    continue; // the Script reference row Unity draws in the header
                }

                if (DrawnPropertyNames.Contains(name))
                {
                    continue;
                }

                if (IntentionallyHiddenPropertyNames.Contains(name))
                {
                    continue;
                }

                missing.Add(name);
            }

            if (missing.Count == 0)
            {
                return;
            }

            loggedMissingProperty = true;
            Debug.LogWarning(
                "[EasyAdMob] AdManagerEditor: AdManager has serialized field(s) this inspector does not draw: "
                + string.Join(", ", missing.ToArray())
                + ". They are still saved and still used by the runtime; draw them in Editor/AdManagerEditor.cs, "
                + "or add their names to IntentionallyHiddenPropertyNames there if they are meant to stay hidden.");
        }
    }
}
#endif