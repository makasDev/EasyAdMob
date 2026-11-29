#if UNITY_EDITOR
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace EasyAdMob.Editor
{
    /// <summary>
    /// Inspector for <see cref="AdManager"/>. Every field except the ordered rewarded ad-unit
    /// chain is drawn by Unity's default inspector - this editor only appends the drag-to-reorder
    /// list for that chain, because the order of the list *is* the priority the runtime uses,
    /// so a plain "Size / Element 0" array cannot express it.
    ///
    /// All data access goes through <see cref="SerializedProperty"/>. No fields of AdManager are
    /// read or written directly, and the field definitions stay in Runtime/AdManager.cs.
    /// </summary>
    // Fully qualified: inside namespace EasyAdMob.Editor the bare name "Editor" resolves
    // to this namespace rather than to the UnityEditor.Editor type, which is a compile
    // error rather than a warning.
    [CustomEditor(typeof(AdManager))]
    [CanEditMultipleObjects] // multi-editing the other fields via the default inspector is safe
    public class AdManagerEditor : UnityEditor.Editor
    {
        // Must stay in sync with the serialized field on AdManager. It is [HideInInspector] there,
        // so without this editor it would surface as the raw array UI instead of a reorderable list.
        private const string RewardedWaterfallPropertyName = "rewardedAdUnitIds";

        // Header drawn above the rows. Deliberately short - the reorderable list header clips.
        private const string RewardedWaterfallHeader = "Order: highest floor price first";

        private const string WaterfallExplanation =
            "Ad units are requested top to bottom: the first entry is your highest floor price unit, " +
            "and the ones below it are progressively cheaper catch-alls. A unit is only requested when " +
            "the one above it failed to load, and every new ad attempt starts again from the top. " +
            "Entries left blank are skipped, and each fallback costs its own request, so keep the chain short.";

        private const string MultiSelectionNote =
            "Select a single [AdManager] to reorder its rewarded ad unit waterfall.";

        // Cached across OnInspectorGUI passes: a ReorderableList rebuilt on every pass loses its
        // selection and the row currently being dragged, which breaks reordering and removal.
        private ReorderableList rewardedWaterfall;

        // Guards the missing-property warning so it is logged once, not on every repaint.
        private bool loggedMissingProperty;

        private void OnEnable()
        {
            rewardedWaterfall = null;
            loggedMissingProperty = false;
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            DrawDefaultInspector();   // unit ids, toggles, knobs and headers - everything else
            DrawRewardedWaterfall(); // then the ordered chain, as the last thing on the component

            serializedObject.ApplyModifiedProperties();
        }

        /// <summary>
        /// Draws the ordered rewarded ad-unit chain as a drag-to-reorder list, plus a short note on
        /// the semantics: top is tried first, a lower entry is only requested when the one above it
        /// failed to load, and every new attempt restarts from the top.
        /// </summary>
        private void DrawRewardedWaterfall()
        {
            SerializedProperty property = serializedObject.FindProperty(RewardedWaterfallPropertyName);

            if (property == null || !property.isArray)
            {
                // Not swallowed: the field was renamed, removed or retyped on AdManager, and the
                // inspector would otherwise silently omit a chain the runtime may still be reading.
                if (!loggedMissingProperty)
                {
                    loggedMissingProperty = true;
                    Debug.LogWarning(
                        "[EasyAdMob] AdManagerEditor: '" + RewardedWaterfallPropertyName + "' on " +
                        "AdManager is not an array serialized property, so the rewarded ad unit " +
                        "waterfall is not drawn. The field may have been renamed, removed or retyped.");
                }
                return;
            }

            GUILayout.Space(6);
            EditorGUILayout.LabelField("Rewarded Ad Unit Waterfall", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(WaterfallExplanation, MessageType.Info);

            if (targets.Length > 1)
            {
                // The list derives row counts from the selection and cannot reorder mixed values,
                // so multi-editing is left to the default inspector and the chain is left alone.
                EditorGUILayout.HelpBox(MultiSelectionNote, MessageType.Info);
                return;
            }

            if (rewardedWaterfall == null)
            {
                rewardedWaterfall = BuildRewardedWaterfallList(property);
            }

            rewardedWaterfall.DoLayoutList();
        }

        /// <summary>
        /// Builds the reorderable list bound to the serialized array. The SerializedProperty
        /// constructor is the one UnityEditorInternal.ReorderableList exposes (2019.1 through
        /// Unity 6), so no IList adaptor is needed for a plain string[] field.
        /// </summary>
        private static ReorderableList BuildRewardedWaterfallList(SerializedProperty property)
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
                EditorGUI.LabelField(rect, RewardedWaterfallHeader, EditorStyles.boldLabel);
            };

            list.drawElementCallback = (rect, index, isActive, isFocused) =>
            {
                // Always ask the list for its property rather than the one captured at build time:
                // the default add/remove behaviour replaces it, and a stale wrapper would stop
                // resolving rows after the first insert or delete.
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
    }
}
#endif