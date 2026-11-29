#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace EasyAdMob.Editor
{
    public class AdManagerSetupMenu : EditorWindow
    {
        private const string ADMOB_PACKAGE_URL = "https://github.com/googleads/googleads-mobile-unity/releases/download/v11.4.0/GoogleMobileAds-v11.4.0.unitypackage";
        private const string TEMP_FILE_PATH = "Temp/GoogleMobileAds.unitypackage";
        private const string SCRIPTING_DEFINE_SYMBOL = "EASY_ADMOB_GOOGLE_MOBILE_ADS";

        private const string TEST_ANDROID_APP_ID = "ca-app-pub-3940256099942544~3347511713";
        private const string TEST_IOS_APP_ID = "ca-app-pub-3940256099942544~1458002511";
        private const string TEST_BANNER_ID = "ca-app-pub-3940256099942544/6300978111";
        private const string TEST_INTERSTITIAL_ID = "ca-app-pub-3940256099942544/1033173712";
        private const string TEST_REWARDED_ID = "ca-app-pub-3940256099942544/5224354917";
        private const string TEST_REWARDED_INTERSTITIAL_ID = "ca-app-pub-3940256099942544/5354046379";

        // EditorPrefs keys — namespaced per-project via PlayerSettings.productGUID so
        // multiple projects on the same machine don't stomp on each other's saved IDs.
        private const string PREFS_PREFIX = "EasyAdMob.SetupMenu.";

        // App IDs use a tilde between the publisher block and the app number:
        //   ca-app-pub-XXXXXXXXXXXXXXXX~YYYYYYYYYY
        // Ad unit IDs use a forward slash instead:
        //   ca-app-pub-XXXXXXXXXXXXXXXX/YYYYYYYYYY
        // The digit counts (16 and 10) match every real and test ID Google has published,
        // so this is a safe, tight check without being fragile to minor future variance.
        private static readonly Regex AppIdPattern = new Regex(@"^ca-app-pub-\d{16}~\d{10}$", RegexOptions.Compiled);
        private static readonly Regex AdUnitIdPattern = new Regex(@"^ca-app-pub-\d{16}/\d{10}$", RegexOptions.Compiled);

        private enum IdKind { AppId, AdUnitId }

        private static bool IsValidId(string value, IdKind kind)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            return kind == IdKind.AppId
                ? AppIdPattern.IsMatch(value.Trim())
                : AdUnitIdPattern.IsMatch(value.Trim());
        }

        private bool isDownloading = false;
        private float downloadProgress = 0f;

        // Each field now has a paired "is this a custom (user-entered) value?" flag.
        // When false, the field is still showing the test id and is rendered as a
        // grayed-out placeholder; when true, it's the user's real id and renders normally.
        private string androidAppId = TEST_ANDROID_APP_ID;
        private bool androidAppIdIsCustom = false;

        private string iosAppId = TEST_IOS_APP_ID;
        private bool iosAppIdIsCustom = false;

        private string bannerId = TEST_BANNER_ID;
        private bool bannerIdIsCustom = false;

        private string interstitialId = TEST_INTERSTITIAL_ID;
        private bool interstitialIdIsCustom = false;

        private string rewardedId = TEST_REWARDED_ID;
        private bool rewardedIdIsCustom = false;

        private string rewardedInterstitialId = TEST_REWARDED_INTERSTITIAL_ID;
        private bool rewardedInterstitialIdIsCustom = false;

        [MenuItem("Tools/EasyAdMob/Setup Wizard", false, 0)]
        public static void ShowWindow()
        {
            var window = GetWindow<AdManagerSetupMenu>("EasyAdMob Setup");
            window.minSize = new Vector2(440, 760);
            window.Show();
        }

        private void OnEnable()
        {
            LoadPersistedIds();
        }

        private void OnDisable()
        {
            // Defensive flush: guarantees whatever is currently in the in-memory fields is
            // written out when the window closes, loses focus during an assembly reload, or
            // Unity itself is closing - so a save is never dependent purely on the last
            // keystroke's EndChangeCheck() having fired.
            SavePersistedIds();
        }

        private void OnGUI()
        {
            float originalLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 150f;

            GUILayout.Space(10);
            EditorGUILayout.LabelField("EasyAdMob Setup Wizard", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Use this wizard to install dependencies, configure App/Ad IDs, and setup AdManager in your scene.", MessageType.Info);
            
            GUILayout.Space(10);

            bool hasAdMobAssembly = CheckAdMobInstalled();
            
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Step 1: Dependencies & Symbols", EditorStyles.boldLabel);
            
            if (hasAdMobAssembly)
            {
                EditorGUILayout.HelpBox("Google Mobile Ads SDK is installed!", MessageType.Info);
            }
            else
            {
                EditorGUILayout.HelpBox("Google Mobile Ads SDK not detected.", MessageType.Warning);
                
                GUI.enabled = !isDownloading;
                if (GUILayout.Button(isDownloading ? $"Downloading ({downloadProgress * 100:F0}%)..." : "Download & Install Google Mobile Ads", GUILayout.Height(30)))
                {
                    DownloadAndInstallAdMob();
                }
                GUI.enabled = true;
            }

            bool hasDefine = HasScriptingDefineSymbol();
            if (!hasDefine && GUILayout.Button("Add Scripting Define Symbol", GUILayout.Height(30)))
            {
                AddScriptingDefineSymbol();
            }
            EditorGUILayout.EndVertical();

            GUILayout.Space(10);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Step 2: Android SDK Architecture", EditorStyles.boldLabel);
            GUILayout.Space(4);

            bool? isNextGen = IsNextGenAndroidSdkActive();

            if (isNextGen == null)
            {
                EditorGUILayout.HelpBox("Could not read the current architecture from GoogleMobileAdsSettings. Install/select the Google Mobile Ads SDK first.", MessageType.Warning);

                // Disabled when the SDK isn't installed yet - the menu item it triggers
                // only exists after the Google Mobile Ads package is in the project.
                using (new EditorGUI.DisabledScope(!hasAdMobAssembly))
                {
                    if (GUILayout.Button("Fix: Open Google Mobile Ads Settings", GUILayout.Height(30)))
                    {
                        // Deferred: opening a window mid-layout can desync IMGUI's layout
                        // stack, same reason as the other deferred buttons in this window.
                        EditorApplication.delayCall += () =>
                        {
                            // GetOrCreateGoogleMobileAdsSettings tries silently first
                            // (reflection -> self-create) and only falls back to opening
                            // the plugin's Settings window if all else fails.
                            Type settingsType = FindGoogleMobileAdsSettingsType();
                            if (settingsType != null)
                            {
                                GetOrCreateGoogleMobileAdsSettings(settingsType);
                            }
                            else
                            {
                                Debug.LogWarning("[EasyAdMob] Google Mobile Ads SDK not loaded yet - import it in Step 1 first.");
                            }
                            Repaint();
                        };
                    }
                }
                if (!hasAdMobAssembly)
                {
                    EditorGUILayout.HelpBox("Import the Google Mobile Ads SDK in Step 1 first.", MessageType.None);
                }
            }
            else if (isNextGen.Value)
            {
                EditorGUILayout.HelpBox("Currently using the GMA Next-Gen SDK.", MessageType.Info);
            }
            else
            {
                EditorGUILayout.HelpBox("Currently using the standard Google Mobile Ads SDK. The Next-Gen SDK improves latency and stability, and requires min API level 24+.", MessageType.Info);

                if (GUILayout.Button("Switch to Next-Gen Android SDK", GUILayout.Height(30)))
                {
                    // Deferred: EditorUtility.DisplayDialog runs its own modal loop, and firing
                    // it directly inside a button's if-block (itself nested in BeginVertical)
                    // can desync IMGUI's layout stack for this OnGUI pass, producing a spurious
                    // "EndLayoutGroup: BeginLayoutGroup must be called first" warning. Deferring
                    // with delayCall lets this OnGUI call finish and unwind its layout groups
                    // cleanly first, then shows the dialog on the next editor tick.
                    EditorApplication.delayCall += TrySwitchToNextGenAndroidSdkFromButton;
                }
            }
            EditorGUILayout.EndVertical();

            GUILayout.Space(10);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Step 3: App & Ad Unit IDs", EditorStyles.boldLabel);
            GUILayout.Space(4);

            EditorGUILayout.LabelField("Google Mobile Ads App IDs", EditorStyles.miniBoldLabel);
            androidAppId = DrawIdField("Android App ID", androidAppId, TEST_ANDROID_APP_ID, IdKind.AppId, ref androidAppIdIsCustom);
            iosAppId = DrawIdField("iOS App ID", iosAppId, TEST_IOS_APP_ID, IdKind.AppId, ref iosAppIdIsCustom);

            GUILayout.Space(6);
            EditorGUILayout.LabelField("Ad Unit IDs", EditorStyles.miniBoldLabel);
            bannerId = DrawIdField("Banner ID", bannerId, TEST_BANNER_ID, IdKind.AdUnitId, ref bannerIdIsCustom);
            interstitialId = DrawIdField("Interstitial ID", interstitialId, TEST_INTERSTITIAL_ID, IdKind.AdUnitId, ref interstitialIdIsCustom);
            rewardedId = DrawIdField("Rewarded ID", rewardedId, TEST_REWARDED_ID, IdKind.AdUnitId, ref rewardedIdIsCustom);
            rewardedInterstitialId = DrawIdField("Rewarded Interstitial ID", rewardedInterstitialId, TEST_REWARDED_INTERSTITIAL_ID, IdKind.AdUnitId, ref rewardedInterstitialIdIsCustom);

            GUILayout.Space(10);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Fill Test IDs", GUILayout.Height(30)))
            {
                // Deferred for the same reason as the Next-Gen SDK button: TryFillTestIDs() can
                // show a confirmation dialog, and doing that while still inside this
                // BeginHorizontal/BeginVertical pair desyncs IMGUI's layout stack for this frame.
                EditorApplication.delayCall += TryFillTestIDs;
            }

            if (GUILayout.Button("Apply IDs to Project & Scene", GUILayout.Height(30)))
            {
                EditorApplication.delayCall += () => TryApplyIDsToProjectAndScene();
            }
            EditorGUILayout.EndHorizontal();
            
            EditorGUILayout.EndVertical();

            GUILayout.Space(10);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Step 4: Scene Setup", EditorStyles.boldLabel);
            GUILayout.Space(4);

            if (GUILayout.Button("Create [AdManager] in Active Scene", GUILayout.Height(30)))
            {
                // Snapshot BEFORE anything runs: CreateAdManagerInScene() creates a GameObject,
                // which immediately dirties the active scene. If we check isDirty after that,
                // it's always true and the "unsaved changes" dialog fires on every click,
                // regardless of whether the user actually had pre-existing unsaved work.
                // "No pre-existing unsaved work" -> safe to skip that later dirty-check entirely,
                // since any dirt found after this point was caused by this button, not the user.
                bool skipUnsavedCheck = !(EditorSceneManager.GetActiveScene().isDirty || AnyOpenSceneIsDirty());

                // Deferred: TryApplyIDsToProjectAndScene() can show the invalid-ID dialog, which
                // caused this exact button to trigger the layout warning before this fix.
                EditorApplication.delayCall += () =>
                {
                    GameObject adManagerGo = CreateAdManagerInScene();
                    ApplyAdUnitIdsToGameObject(adManagerGo); // direct - the scan can't see an unsaved/unlisted scene
                    TryApplyIDsToProjectAndScene(skipUnsavedCheck); // also syncs App IDs, Gradle/kotlinx toggles, and every other scene in Build Settings
                };
            }

            GUILayout.Space(4);

            if (GUILayout.Button("Generate Showcase Demo Scene", GUILayout.Height(30)))
            {
                // Same reasoning as above: snapshot before EditorSceneManager.NewScene() runs,
                // since a freshly created scene is dirty by definition until saved, and that
                // must not be mistaken for "the user had unrelated unsaved work".
                bool skipUnsavedCheck = !(EditorSceneManager.GetActiveScene().isDirty || AnyOpenSceneIsDirty());
                EditorApplication.delayCall += () => GenerateShowcaseScene(skipUnsavedCheck);
            }
            EditorGUILayout.EndVertical();

            EditorGUIUtility.labelWidth = originalLabelWidth;
        }

        /// <summary>
        /// Draws a single ID field with test/custom visual treatment.
        /// - If the field currently holds the test value (isCustom == false), it's drawn
        ///   grayed out with a "(Test ID)" suffix label, mimicking a placeholder.
        /// - The moment the user types a value different from the test id, isCustom flips
        ///   to true, the field renders as a normal active text box, and the value persists.
        /// - If the user clears the field back to empty or back to the exact test value,
        ///   it flips back to the test/placeholder state.
        /// </summary>
        private static GUIStyle placeholderFieldStyle;

        private static GUIStyle GetPlaceholderFieldStyle()
        {
            // Lazily built so it picks up the active skin's textField as a base (dark/light skin safe).
            if (placeholderFieldStyle == null)
            {
                placeholderFieldStyle = new GUIStyle(EditorStyles.textField);
                Color dim = EditorGUIUtility.isProSkin
                    ? new Color(0.6f, 0.6f, 0.6f)
                    : new Color(0.45f, 0.45f, 0.45f);
                placeholderFieldStyle.normal.textColor = dim;
                placeholderFieldStyle.focused.textColor = dim;
            }
            return placeholderFieldStyle;
        }

        private static GUIStyle invalidFieldStyle;

        private static GUIStyle GetInvalidFieldStyle()
        {
            if (invalidFieldStyle == null)
            {
                invalidFieldStyle = new GUIStyle(EditorStyles.textField);
                Color warn = new Color(1f, 0.45f, 0.4f); // soft red, readable on both skins
                invalidFieldStyle.normal.textColor = warn;
                invalidFieldStyle.focused.textColor = warn;
            }
            return invalidFieldStyle;
        }

        private string DrawIdField(string label, string currentValue, string testValue, IdKind kind, ref bool isCustom)
        {
            bool currentIsValid = !isCustom || IsValidId(currentValue, kind);

            EditorGUILayout.BeginHorizontal();

            // Field stays editable either way - only the text color changes so it reads
            // like a placeholder (dimmed) or a bad value (red) without blocking input.
            GUIStyle style;
            if (!isCustom)
            {
                style = GetPlaceholderFieldStyle();
            }
            else if (!currentIsValid)
            {
                style = GetInvalidFieldStyle();
            }
            else
            {
                style = EditorStyles.textField;
            }

            // BeginChangeCheck/EndChangeCheck is the correct way to detect "the user actually
            // changed this control" in IMGUI. Comparing the returned string to the old one
            // directly is unreliable here: OnGUI runs multiple passes per frame (Layout,
            // Repaint, mouse-move repaints, etc.) and can re-enter with stale arguments,
            // so a plain "newValue != currentValue" check can both mis-fire and, worse,
            // silently no-op on real edits depending on which pass happens to call this.
            // That mismatch is what was making saving feel inconsistent.
            EditorGUI.BeginChangeCheck();
            string newValue = EditorGUILayout.TextField(label, currentValue, style);
            bool changed = EditorGUI.EndChangeCheck();

            if (!isCustom)
            {
                GUILayout.Label("(Test ID)", EditorStyles.miniLabel, GUILayout.Width(60));
            }
            else
            {
                GUILayout.Space(64); // keep field width consistent whether or not the tag is shown
            }

            EditorGUILayout.EndHorizontal();

            if (isCustom && !currentIsValid)
            {
                string expected = kind == IdKind.AppId
                    ? "ca-app-pub-XXXXXXXXXXXXXXXX~YYYYYYYYYY"
                    : "ca-app-pub-XXXXXXXXXXXXXXXX/YYYYYYYYYY";
                EditorGUILayout.HelpBox($"Doesn't look like a valid {(kind == IdKind.AppId ? "App ID" : "Ad Unit ID")}. Expected format: {expected}", MessageType.Warning);
            }

            if (!changed)
            {
                return currentValue;
            }

            if (string.IsNullOrEmpty(newValue) || newValue == testValue)
            {
                // user cleared it or retyped the test id manually -> revert to test/placeholder state
                isCustom = false;
                SavePersistedIds();
                return testValue;
            }

            isCustom = true;
            SavePersistedIds();
            return newValue;
        }

        private void TryFillTestIDs()
        {
            bool anyCustom = androidAppIdIsCustom || iosAppIdIsCustom || bannerIdIsCustom
                || interstitialIdIsCustom || rewardedIdIsCustom || rewardedInterstitialIdIsCustom;

            if (anyCustom)
            {
                bool confirmed = EditorUtility.DisplayDialog(
                    "Overwrite Custom Ad IDs?",
                    "You have custom Ad/App IDs entered. Filling test IDs will overwrite them. This cannot be undone from within the wizard.",
                    "Overwrite with Test IDs",
                    "Cancel");

                if (!confirmed)
                {
                    Debug.Log("[EasyAdMob] Fill Test IDs cancelled - custom IDs were preserved.");
                    return;
                }
            }

            FillTestIDs();
        }

        private void FillTestIDs()
        {
            androidAppId = TEST_ANDROID_APP_ID;
            androidAppIdIsCustom = false;

            iosAppId = TEST_IOS_APP_ID;
            iosAppIdIsCustom = false;

            bannerId = TEST_BANNER_ID;
            bannerIdIsCustom = false;

            interstitialId = TEST_INTERSTITIAL_ID;
            interstitialIdIsCustom = false;

            rewardedId = TEST_REWARDED_ID;
            rewardedIdIsCustom = false;

            rewardedInterstitialId = TEST_REWARDED_INTERSTITIAL_ID;
            rewardedInterstitialIdIsCustom = false;

            SavePersistedIds();
            Debug.Log("[EasyAdMob] Filled fields with default AdMob Test IDs.");
        }

        // ===================== PERSISTENCE =====================

        private static string ProjectKey => PlayerSettings.productGUID.ToString();

        private static string PrefKey(string field) => $"{PREFS_PREFIX}{ProjectKey}.{field}";

        private void LoadPersistedIds()
        {
            LoadField("androidAppId", TEST_ANDROID_APP_ID, out androidAppId, out androidAppIdIsCustom);
            LoadField("iosAppId", TEST_IOS_APP_ID, out iosAppId, out iosAppIdIsCustom);
            LoadField("bannerId", TEST_BANNER_ID, out bannerId, out bannerIdIsCustom);
            LoadField("interstitialId", TEST_INTERSTITIAL_ID, out interstitialId, out interstitialIdIsCustom);
            LoadField("rewardedId", TEST_REWARDED_ID, out rewardedId, out rewardedIdIsCustom);
            LoadField("rewardedInterstitialId", TEST_REWARDED_INTERSTITIAL_ID, out rewardedInterstitialId, out rewardedInterstitialIdIsCustom);
        }

        private void LoadField(string fieldName, string testValue, out string value, out bool isCustom)
        {
            string customKey = PrefKey(fieldName);
            string savedValue = EditorPrefs.GetString(customKey, string.Empty);

            if (!string.IsNullOrEmpty(savedValue) && savedValue != testValue)
            {
                value = savedValue;
                isCustom = true;
            }
            else
            {
                value = testValue;
                isCustom = false;
            }
        }

        private void SavePersistedIds()
        {
            SaveField("androidAppId", androidAppId, androidAppIdIsCustom);
            SaveField("iosAppId", iosAppId, iosAppIdIsCustom);
            SaveField("bannerId", bannerId, bannerIdIsCustom);
            SaveField("interstitialId", interstitialId, interstitialIdIsCustom);
            SaveField("rewardedId", rewardedId, rewardedIdIsCustom);
            SaveField("rewardedInterstitialId", rewardedInterstitialId, rewardedInterstitialIdIsCustom);
        }

        private void SaveField(string fieldName, string value, bool isCustom)
        {
            string key = PrefKey(fieldName);
            if (isCustom)
            {
                EditorPrefs.SetString(key, value);
            }
            else
            {
                EditorPrefs.DeleteKey(key);
            }
        }

        private bool CheckAdMobInstalled()
        {
            return AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => a.GetName().Name == "GoogleMobileAds.Core" || a.GetName().Name == "GoogleMobileAds");
        }

        private void DownloadAndInstallAdMob()
        {
            isDownloading = true;
            downloadProgress = 0f;

            // Auto-create the settings asset as soon as the package finishes importing,
            // so Step 2/3 detect it without the user ever opening the plugin's settings.
            AssetDatabase.importPackageCompleted += OnAdMobPackageImported;
            AssetDatabase.importPackageFailed += OnAdMobPackageImportFailed;

            UnityWebRequest request = UnityWebRequest.Get(ADMOB_PACKAGE_URL);
            UnityWebRequestAsyncOperation operation = request.SendWebRequest();

            EditorApplication.CallbackFunction updateProgress = null;
            updateProgress = () =>
            {
                if (!operation.isDone)
                {
                    downloadProgress = operation.progress;
                    Repaint();
                }
                else
                {
                    EditorApplication.update -= updateProgress;
                    isDownloading = false;

                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Debug.LogError($"[EasyAdMob] Failed to download SDK: {request.error}");
                        EditorUtility.DisplayDialog("Download Error", request.error, "OK");
                        AssetDatabase.importPackageCompleted -= OnAdMobPackageImported;
                        AssetDatabase.importPackageFailed -= OnAdMobPackageImportFailed;
                    }
                    else
                    {
                        File.WriteAllBytes(TEMP_FILE_PATH, request.downloadHandler.data);
                        Debug.Log("[EasyAdMob] Download finished. Unpacking package...");
                        
                        AddScriptingDefineSymbol();
                        AssetDatabase.ImportPackage(TEMP_FILE_PATH, interactive: false);
                        // Note: importPackageCompleted fires after the user confirms the
                        // import dialog and the import finishes (followed by a domain reload).
                    }
                    Repaint();
                }
            };

            EditorApplication.update += updateProgress;
        }

        private void OnAdMobPackageImported(string packageName)
        {
            AssetDatabase.importPackageCompleted -= OnAdMobPackageImported;
            AssetDatabase.importPackageFailed -= OnAdMobPackageImportFailed;
            Debug.Log($"[EasyAdMob] Imported '{packageName}'. Ensuring GoogleMobileAdsSettings asset exists...");

            // After import + domain reload, run on the next editor tick so the plugin's
            // editor assembly is fully loaded before we reflect on it.
            EditorApplication.delayCall += () =>
            {
                Type settingsType = FindGoogleMobileAdsSettingsType();
                if (settingsType != null)
                {
                    GetOrCreateGoogleMobileAdsSettings(settingsType);
                }
                Repaint();
            };
        }

        private void OnAdMobPackageImportFailed(string packageName, string errorMessage)
        {
            AssetDatabase.importPackageCompleted -= OnAdMobPackageImported;
            AssetDatabase.importPackageFailed -= OnAdMobPackageImportFailed;
            Debug.LogError($"[EasyAdMob] Package import failed: {errorMessage}");
        }

        // ===================== GOOGLE MOBILE ADS SETTINGS RESOLUTION =====================

        /// <summary>
        /// Finds the plugin's internal GoogleMobileAdsSettings type by scanning loaded
        /// assemblies instead of relying on Type.GetType with a hardcoded assembly name,
        /// which breaks whenever Google renames the editor assembly between versions.
        /// </summary>
        private static Type FindGoogleMobileAdsSettingsType()
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = asm.GetType("GoogleMobileAds.Editor.GoogleMobileAdsSettings");
                if (type != null)
                {
                    return type;
                }
            }
            return null;
        }

        /// <summary>
        /// Returns the GoogleMobileAdsSettings asset, creating it if it doesn't exist yet.
        /// The GMA plugin ships without this asset and only creates it lazily (normally when
        /// its own Settings window opens), which is why a fresh import leaves the wizard
        /// blind. Resolution order:
        ///   1. Load the existing asset from Resources.
        ///   2. Invoke the plugin's static Instance getter (internal in most versions) -
        ///      its lazy-creation side effect writes the asset to disk.
        ///   3. Create the asset ourselves at the exact path the plugin expects. The plugin's
        ///      own Instance getter Resources.Load()s by that name later, so it adopts ours.
        ///   4. Open the plugin's "Assets > Google Mobile Ads > Settings..." window via
        ///      ExecuteMenuItem as a last resort - its OnEnable guarantees creation.
        /// </summary>
        private static UnityEngine.Object GetOrCreateGoogleMobileAdsSettings(Type settingsType)
        {
            if (settingsType == null)
            {
                return null;
            }

            // 1. Already on disk?
            UnityEngine.Object settings = Resources.Load("GoogleMobileAdsSettings");
            if (settings != null)
            {
                return settings;
            }

            // 2. Force the plugin to create it via its lazy Instance getter.
            //    Internal in most plugin versions, so NonPublic is required - this was the
            //    original bug: Public-only reflection silently returned null here.
            PropertyInfo instanceProp = settingsType.GetProperty(
                "Instance",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (instanceProp != null)
            {
                settings = instanceProp.GetValue(null) as UnityEngine.Object;
                if (settings != null)
                {
                    return settings;
                }
            }

            // 3. Create the asset ourselves at the path the plugin expects.
            try
            {
                settings = ScriptableObject.CreateInstance(settingsType);

                const string dir = "Assets/GoogleMobileAds/Resources";
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                AssetDatabase.CreateAsset(settings, $"{dir}/GoogleMobileAdsSettings.asset");
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                Debug.Log("[EasyAdMob] Created GoogleMobileAdsSettings.asset automatically.");
                return settings;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[EasyAdMob] Could not create GoogleMobileAdsSettings.asset directly: {e.Message}");
            }

            // 4. Last resort: open the plugin's Settings window. Its OnEnable accesses
            //    GoogleMobileAdsSettings.Instance, which creates the asset on disk.
            //    ExecuteMenuItem works even though the window class is internal to the plugin.
            if (EditorApplication.ExecuteMenuItem("Assets/Google Mobile Ads/Settings..."))
            {
                AssetDatabase.Refresh();
                settings = Resources.Load("GoogleMobileAdsSettings");
                if (settings != null)
                {
                    Debug.Log("[EasyAdMob] Opened the Google Mobile Ads Settings window to initialize the settings asset. You can close it - the wizard will now detect the asset.");
                }
                return settings;
            }

            return null;
        }

        /// <summary>
        /// Validates every field before writing anything to the project/scene. Test-id fields
        /// are always valid (they're Google's own values), so this only ever blocks on a
        /// custom value the user typed wrong. Shows exactly which field(s) are bad and lets
        /// them choose to fix it first or apply anyway (in case the format check is ever
        /// wrong about some new, valid AdMob id shape).
        /// </summary>
        /// <param name="skipUnsavedScenesCheckOverride">
        /// Pass a pre-click dirty-state snapshot when this is being called right after this same
        /// action already created/modified scene content (e.g. from "Create [AdManager]" or
        /// "Generate Showcase Demo Scene"). Those actions dirty the active scene themselves
        /// before this method runs, so re-checking isDirty at this point would always be true
        /// and would fire the "unsaved changes" warning on every click regardless of whether the
        /// user had any actual pre-existing unsaved work. Pass false (the default) when calling
        /// this directly, e.g. from the plain "Apply IDs to Project & Scene" button, where no
        /// scene mutation has happened yet and a live isDirty check is accurate.
        /// </param>
        private void TryApplyIDsToProjectAndScene(bool skipUnsavedScenesCheckOverride = false)
        {
            var invalidFields = new System.Collections.Generic.List<string>();

            if (androidAppIdIsCustom && !IsValidId(androidAppId, IdKind.AppId)) invalidFields.Add("Android App ID");
            if (iosAppIdIsCustom && !IsValidId(iosAppId, IdKind.AppId)) invalidFields.Add("iOS App ID");
            if (bannerIdIsCustom && !IsValidId(bannerId, IdKind.AdUnitId)) invalidFields.Add("Banner ID");
            if (interstitialIdIsCustom && !IsValidId(interstitialId, IdKind.AdUnitId)) invalidFields.Add("Interstitial ID");
            if (rewardedIdIsCustom && !IsValidId(rewardedId, IdKind.AdUnitId)) invalidFields.Add("Rewarded ID");
            if (rewardedInterstitialIdIsCustom && !IsValidId(rewardedInterstitialId, IdKind.AdUnitId)) invalidFields.Add("Rewarded Interstitial ID");

            if (invalidFields.Count > 0)
            {
                string fieldList = string.Join("\n- ", invalidFields);
                bool applyAnyway = EditorUtility.DisplayDialog(
                    "Invalid Ad/App ID Format",
                    $"The following field(s) don't match the expected AdMob ID format:\n\n- {fieldList}\n\nApplying anyway may break ad loading at runtime.",
                    "Apply Anyway",
                    "Cancel and Fix");

                if (!applyAnyway)
                {
                    Debug.Log($"[EasyAdMob] Apply cancelled - invalid field(s): {string.Join(", ", invalidFields)}");
                    return;
                }

                Debug.LogWarning($"[EasyAdMob] Applying despite invalid field(s): {string.Join(", ", invalidFields)}");
            }

            ApplyIDsToProjectAndScene(skipUnsavedScenesCheckOverride);
        }

        private void ApplyIDsToProjectAndScene(bool skipUnsavedScenesCheckOverride = false)
        {
            Type googleSettingsType = FindGoogleMobileAdsSettingsType();

            if (googleSettingsType != null)
            {
                // GetOrCreate ensures the asset exists instead of giving up and asking the
                // user to open the settings window manually (which was the old behavior).
                UnityEngine.Object settingsInstance = GetOrCreateGoogleMobileAdsSettings(googleSettingsType);

                if (settingsInstance != null)
                {
                    SerializedObject serializedSettings = new SerializedObject(settingsInstance);
                    
                    SerializedProperty adMobAndroidAppIdProp = serializedSettings.FindProperty("adMobAndroidAppId");
                    SerializedProperty adMobIOSAppIdProp = serializedSettings.FindProperty("adMobIOSAppId");

                    if (adMobAndroidAppIdProp != null && !string.IsNullOrEmpty(androidAppId))
                    {
                        adMobAndroidAppIdProp.stringValue = androidAppId.Trim();
                    }

                    if (adMobIOSAppIdProp != null && !string.IsNullOrEmpty(iosAppId))
                    {
                        adMobIOSAppIdProp.stringValue = iosAppId.Trim();
                    }

                    // Gradle build pre-processor / kotlinx.coroutines packaging: plain bools,
                    // safe to force on directly.
                    SetSerializedBool(serializedSettings, "enableGradleBuildPreProcessor", true);
                    SetSerializedBool(serializedSettings, "enableKotlinXCoroutinesPackagingOption", true);

                    serializedSettings.ApplyModifiedProperties();
                    EditorUtility.SetDirty(settingsInstance);
                    AssetDatabase.SaveAssets();
                    Debug.Log("[EasyAdMob] Successfully updated Google Mobile Ads App IDs in Settings!");
                }
                else
                {
                    Debug.LogWarning("[EasyAdMob] Could not find or create GoogleMobileAdsSettings. Open 'Assets > Google Mobile Ads > Settings' once in Unity to create it.");
                }
            }

            Type adManagerType = Type.GetType("EasyAdMob.AdManager, EasyAdMob.Runtime");
            if (adManagerType != null)
            {
                ApplyAdUnitIdsAcrossAllScenes(adManagerType, skipUnsavedScenesCheckOverride);
            }
        }

        /// <summary>
        /// Applies the current Ad Unit IDs directly to a specific AdManager GameObject in the
        /// active scene, bypassing the Build-Settings scene scan entirely.
        ///
        /// This exists because ApplyAdUnitIdsAcrossAllScenes() only finds AdManagers in scenes
        /// registered in Build Settings - and a scene just created by "Create [AdManager]" or
        /// "Generate Showcase Demo Scene" is neither saved to disk yet nor in Build Settings, so
        /// the scan finds nothing and silently no-ops for it. Since we already hold a direct
        /// reference to the AdManager we just created, we apply to it explicitly instead of
        /// relying on a scan that can't see it yet.
        /// </summary>
        private void ApplyAdUnitIdsToGameObject(GameObject adManagerGo)
        {
            if (adManagerGo == null)
            {
                return;
            }

            Type adManagerType = Type.GetType("EasyAdMob.AdManager, EasyAdMob.Runtime");
            if (adManagerType == null)
            {
                return;
            }

            Component adManagerComponent = adManagerGo.GetComponentInChildren(adManagerType, true);
            if (adManagerComponent == null)
            {
                return;
            }

            SerializedObject serializedAdManager = new SerializedObject(adManagerComponent);

            SetSerializedString(serializedAdManager, "bannerAdUnitId", bannerId);
            SetSerializedString(serializedAdManager, "interstitialAdUnitId", interstitialId);
            SetSerializedString(serializedAdManager, "rewardedAdUnitId", rewardedId);
            SetSerializedString(serializedAdManager, "rewardedInterstitialAdUnitId", rewardedInterstitialId);
            ApplyAdUnitIdsToWizardValues(serializedAdManager);

            if (serializedAdManager.ApplyModifiedProperties())
            {
                EditorUtility.SetDirty(adManagerComponent);
                EditorSceneManager.MarkSceneDirty(adManagerGo.scene);
                Debug.Log($"[EasyAdMob] Applied Ad Unit IDs to [AdManager] in active scene: {adManagerGo.scene.name}");
            }
        }

        /// <summary>
        /// Finds every [AdManager] across every scene registered in Build Settings and applies
        /// the current Ad Unit IDs to each one - not just whatever scene happens to be open.
        ///
        /// Scenes not in Build Settings are intentionally skipped: those won't ship in the
        /// build anyway, and scanning literally every .unity file under Assets/ (including old
        /// test scenes, backups, etc.) risks touching things the user never intended to touch.
        /// If a scene needs its AdManager updated, it needs to be in Build Settings first.
        ///
        /// The currently open scene(s) and their dirty state are preserved: any scene opened
        /// here purely to apply IDs is opened additively and closed again afterward, and the
        /// scene the user started in is never force-saved.
        /// </summary>
        /// <param name="skipUnsavedScenesCheck">
        /// When true, skips the live isDirty check below and treats the scene(s) as having had
        /// no pre-existing unsaved work - used when the caller already snapshotted dirty state
        /// before it created/modified anything itself (see TryApplyIDsToProjectAndScene).
        /// </param>
        private void ApplyAdUnitIdsAcrossAllScenes(Type adManagerType, bool skipUnsavedScenesCheck = false)
        {
            EditorBuildSettingsScene[] buildScenes = EditorBuildSettings.scenes;
            if (buildScenes == null || buildScenes.Length == 0)
            {
                Debug.LogWarning("[EasyAdMob] No scenes found in Build Settings. Add your scenes there so the wizard knows which ones to update.");
                return;
            }

            // Remember what was open before we start, so we can restore it exactly afterward.
            string originalSetupPath = EditorSceneManager.GetActiveScene().path;
            var originallyOpenScenePaths = new System.Collections.Generic.List<string>();
            for (int i = 0; i < EditorSceneManager.sceneCount; i++)
            {
                var openScene = EditorSceneManager.GetSceneAt(i);
                if (openScene.isLoaded)
                {
                    originallyOpenScenePaths.Add(openScene.path);
                }
            }

            // If anything in the currently open scene(s) is unsaved, ask first - opening/closing
            // other scenes additively is safe, but we don't want to surprise the user by
            // touching scene state while they have unrelated unsaved edits sitting around.
            // Skipped when the caller already confirmed (via a pre-click snapshot) that there
            // was no unsaved work before its own scene mutation ran.
            if (!skipUnsavedScenesCheck && (EditorSceneManager.GetActiveScene().isDirty || AnyOpenSceneIsDirty()))
            {
                // Two real choices, streamlined into one click each: "Save & Proceed" actively
                // saves every currently open, dirty scene right here instead of just asking the
                // user to go do it manually first, then continues the cross-scene apply. Cancel
                // backs out entirely and touches nothing.
                bool saveAndProceed = EditorUtility.DisplayDialog(
                    "Unsaved Scene Changes",
                    "You have unsaved changes in your currently open scene(s). Applying IDs across all scenes will open and close other scenes in the editor.",
                    "Save && Proceed",
                    "Cancel");

                if (!saveAndProceed)
                {
                    Debug.Log("[EasyAdMob] Cross-scene ID apply cancelled - unsaved scene changes present.");
                    return;
                }

                EditorSceneManager.SaveOpenScenes();
                Debug.Log("[EasyAdMob] Saved open scene(s) before applying IDs across all scenes.");
            }

            int updatedCount = 0;
            int scannedCount = 0;

            foreach (EditorBuildSettingsScene buildScene in buildScenes)
            {
                if (buildScene == null || string.IsNullOrEmpty(buildScene.path) || !buildScene.enabled)
                {
                    continue;
                }

                if (!File.Exists(buildScene.path))
                {
                    Debug.LogWarning($"[EasyAdMob] Skipped missing scene: {buildScene.path}");
                    continue;
                }

                bool wasAlreadyOpen = originallyOpenScenePaths.Contains(buildScene.path);
                Scene scene;

                if (wasAlreadyOpen)
                {
                    scene = EditorSceneManager.GetSceneByPath(buildScene.path);
                }
                else
                {
                    scene = EditorSceneManager.OpenScene(buildScene.path, OpenSceneMode.Additive);
                }

                scannedCount++;
                bool sceneChanged = false;

                foreach (GameObject rootGo in scene.GetRootGameObjects())
                {
                    Component adManagerComponent = rootGo.GetComponentInChildren(adManagerType, true);
                    if (adManagerComponent == null)
                    {
                        continue;
                    }

                    SerializedObject serializedAdManager = new SerializedObject(adManagerComponent);

                    SetSerializedString(serializedAdManager, "bannerAdUnitId", bannerId);
                    SetSerializedString(serializedAdManager, "interstitialAdUnitId", interstitialId);
                    SetSerializedString(serializedAdManager, "rewardedAdUnitId", rewardedId);
                    SetSerializedString(serializedAdManager, "rewardedInterstitialAdUnitId", rewardedInterstitialId);
                    ApplyAdUnitIdsToWizardValues(serializedAdManager);

                    if (serializedAdManager.ApplyModifiedProperties())
                    {
                        EditorUtility.SetDirty(adManagerComponent);
                        sceneChanged = true;
                        updatedCount++;
                        Debug.Log($"[EasyAdMob] Applied Ad Unit IDs to [AdManager] in scene: {buildScene.path}");
                    }
                }

                if (sceneChanged)
                {
                    EditorSceneManager.MarkSceneDirty(scene);
                    EditorSceneManager.SaveScene(scene);
                }

                // Only close scenes we opened ourselves for this pass - never touch a scene
                // the user already had open, even if it turned out to have no AdManager.
                if (!wasAlreadyOpen)
                {
                    EditorSceneManager.CloseScene(scene, true);
                }
            }

            // Restore focus to whatever scene was active before we started.
            if (!string.IsNullOrEmpty(originalSetupPath))
            {
                Scene originalScene = EditorSceneManager.GetSceneByPath(originalSetupPath);
                if (originalScene.IsValid())
                {
                    EditorSceneManager.SetActiveScene(originalScene);
                }
            }

            Debug.Log($"[EasyAdMob] Scanned {scannedCount} scene(s) from Build Settings, updated [AdManager] in {updatedCount}.");
        }

        private bool AnyOpenSceneIsDirty()
        {
            for (int i = 0; i < EditorSceneManager.sceneCount; i++)
            {
                if (EditorSceneManager.GetSceneAt(i).isDirty)
                {
                    return true;
                }
            }
            return false;
        }

        private void SetSerializedString(SerializedObject target, string propertyName, string value)
        {
            SerializedProperty prop = target.FindProperty(propertyName);
            if (prop != null && !string.IsNullOrEmpty(value))
            {
                prop.stringValue = value.Trim();
            }
        }

        /// <summary>
        /// Mirrors the four unit ids the wizard holds into each format's waterfall chain, so the
        /// chain never disagrees with the singular field that is written alongside it. Both are
        /// read at runtime: the singular field when a format's "Use ... Waterfall" toggle is off
        /// (the default), and the chain when it is on. Writing only one of them would leave the
        /// other stale, and whichever the toggle happens to select would silently win.
        ///
        /// Only the FIRST slot is rewritten. The rest of a chain is the developer's own ranking of
        /// their units by floor price, which the wizard has no business overwriting - "Apply IDs"
        /// should refresh the primary unit and leave the catch-alls the user curated in place.
        /// The toggle itself is never touched: whether a format uses a waterfall is the user's
        /// call, not the wizard's.
        /// </summary>
        private void ApplyAdUnitIdsToWizardValues(SerializedObject target)
        {
            SetPrimaryAdUnit(target, "bannerAdUnitId", "bannerAdUnitIds", bannerId);
            SetPrimaryAdUnit(target, "interstitialAdUnitId", "interstitialAdUnitIds", interstitialId);
            SetPrimaryAdUnit(target, "rewardedAdUnitId", "rewardedAdUnitIds", rewardedId);
            SetPrimaryAdUnit(target, "rewardedInterstitialAdUnitId", "rewardedInterstitialAdUnitIds", rewardedInterstitialId);
        }

        /// <summary>
        /// Writes one unit id into a format's chain as its first entry, creating the slot when the
        /// chain is empty and leaving every other entry where the user put it.
        /// </summary>
        private void SetPrimaryAdUnit(
            SerializedObject target,
            string singularPropertyName,
            string chainPropertyName,
            string value)
        {
            // The singular field is written by the caller alongside this, so there is nothing to
            // do with it here; it stays a parameter so the call sites read as "this id, this
            // chain" and so the pair cannot drift apart silently.
            if (string.IsNullOrEmpty(singularPropertyName) || string.IsNullOrEmpty(chainPropertyName))
            {
                return;
            }

            SerializedProperty chain = target.FindProperty(chainPropertyName);

            if (chain == null || !chain.isArray)
            {
                // Older package layout: this format has no chain yet, so there is no primary
                // slot to write. The singular field written next to it is still live, so the
                // format keeps working.
                return;
            }

            if (chain.arraySize == 0)
            {
                chain.InsertArrayElementAtIndex(0);
            }

            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            chain.GetArrayElementAtIndex(0).stringValue = value.Trim();
        }

        private void SetSerializedBool(SerializedObject target, string propertyName, bool value)
        {
            SerializedProperty prop = target.FindProperty(propertyName);
            if (prop != null && prop.propertyType == SerializedPropertyType.Boolean)
            {
                prop.boolValue = value;
            }
        }

        // Confirmed against the actual GoogleMobileAdsSettings source (internal class,
        // GoogleMobileAds.Editor namespace):
        //   public enum GmaAndroidSdk { Standard = 0, NextGen = 1 }
        //   public bool OverrideDefaultGmaAndroidSdk { get; set; }
        //   public int SelectedGmaAndroidSdk { get; set; }
        // The class is internal, so we can't reference GoogleMobileAdsSettings or GmaAndroidSdk
        // by type at compile time from this assembly - but the property names and the int value
        // for NextGen are now known for certain rather than guessed, so plain reflection on the
        // public properties is safe and doesn't need SerializedObject/enum-name matching at all.
        private const int GMA_ANDROID_SDK_NEXT_GEN = 1;

        /// <summary>
        /// Entry point for the "Switch to Next-Gen Android SDK" button. Called via
        /// EditorApplication.delayCall rather than directly inside the button's if-block, since
        /// this shows EditorUtility.DisplayDialog and doing that mid-layout (nested inside
        /// Step 2's BeginVertical) is what causes the "EndLayoutGroup: BeginLayoutGroup must be
        /// called first" console warning on this window.
        /// </summary>
        private void TrySwitchToNextGenAndroidSdkFromButton()
        {
            Type googleSettingsType = FindGoogleMobileAdsSettingsType();
            UnityEngine.Object settingsInstance = googleSettingsType != null
                ? GetOrCreateGoogleMobileAdsSettings(googleSettingsType)
                : null;

            if (settingsInstance == null || googleSettingsType == null)
            {
                Debug.LogWarning("[EasyAdMob] Could not switch Android SDK architecture: GoogleMobileAdsSettings asset not found.");
                EditorUtility.DisplayDialog("GoogleMobileAdsSettings Not Found", "Open 'Assets > Google Mobile Ads > Settings' once to create the settings asset, then try again.", "OK");
                return;
            }

            bool confirmSwitch = EditorUtility.DisplayDialog(
                "Switch to Next-Gen Android SDK?",
                "This switches your project's Google Mobile Ads Android architecture to the Next-Gen SDK. This requires minimum API level 24+. You can switch back to the standard SDK at any time from Assets > Google Mobile Ads > Settings.",
                "Switch",
                "Cancel");

            if (confirmSwitch)
            {
                TrySwitchToNextGenAndroidSdk(settingsInstance, googleSettingsType);
            }
            else
            {
                Debug.Log("[EasyAdMob] Next-Gen Android SDK switch cancelled by user.");
            }
        }

        /// <summary>
        /// Switches the project to the GMA Next-Gen Android SDK architecture by setting
        /// OverrideDefaultGmaAndroidSdk = true and SelectedGmaAndroidSdk = 1 (NextGen) via
        /// reflection on the confirmed public properties. Returns true on success so the caller
        /// can report it distinctly from "already on Next-Gen" or "failed".
        /// </summary>
        private bool TrySwitchToNextGenAndroidSdk(UnityEngine.Object settingsInstance, Type googleSettingsType)
        {
            PropertyInfo overrideProp = googleSettingsType.GetProperty("OverrideDefaultGmaAndroidSdk", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo selectedProp = googleSettingsType.GetProperty("SelectedGmaAndroidSdk", BindingFlags.Public | BindingFlags.Instance);

            if (overrideProp == null || selectedProp == null || !overrideProp.CanWrite || !selectedProp.CanWrite)
            {
                Debug.LogWarning("[EasyAdMob] Could not find the expected Next-Gen SDK properties on GoogleMobileAdsSettings. Your installed plugin version may differ - please switch it manually in Assets > Google Mobile Ads > Settings.");
                return false;
            }

            overrideProp.SetValue(settingsInstance, true);
            selectedProp.SetValue(settingsInstance, GMA_ANDROID_SDK_NEXT_GEN);

            EditorUtility.SetDirty(settingsInstance);
            AssetDatabase.SaveAssets();
            Debug.Log("[EasyAdMob] Switched Google Mobile Ads Android architecture to Next-Gen SDK.");
            return true;
        }

        /// <summary>
        /// Reads the current Android SDK architecture (Standard vs Next-Gen) for display in the
        /// wizard, without needing to reference the internal GoogleMobileAdsSettings type.
        /// Returns null if the settings asset or properties can't be found/read.
        /// Note: read-only on purpose - this must NOT create the asset just by opening the wizard.
        /// </summary>
        private bool? IsNextGenAndroidSdkActive()
        {
            Type googleSettingsType = FindGoogleMobileAdsSettingsType();
            if (googleSettingsType == null)
            {
                return null;
            }

            UnityEngine.Object settingsInstance = Resources.Load("GoogleMobileAdsSettings");
            if (settingsInstance == null)
            {
                return null;
            }

            PropertyInfo overrideProp = googleSettingsType.GetProperty("OverrideDefaultGmaAndroidSdk", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo selectedProp = googleSettingsType.GetProperty("SelectedGmaAndroidSdk", BindingFlags.Public | BindingFlags.Instance);
            if (overrideProp == null || selectedProp == null)
            {
                return null;
            }

            bool overrideEnabled = (bool)overrideProp.GetValue(settingsInstance);
            if (!overrideEnabled)
            {
                return false; // Not overridden -> effectively Standard, matching EffectiveGmaAndroidSdk's own fallback.
            }

            int selected = (int)selectedProp.GetValue(settingsInstance);
            return selected == GMA_ANDROID_SDK_NEXT_GEN;
        }

        private GameObject CreateAdManagerInScene()
        {
            Type adManagerType = Type.GetType("EasyAdMob.AdManager, EasyAdMob.Runtime");
            
            UnityEngine.Object existingInstance = null;
            if (adManagerType != null)
            {
                existingInstance = FindObjectOfTypeCustom(adManagerType);
            }

            if (existingInstance != null)
            {
                Selection.activeGameObject = ((Component)existingInstance).gameObject;
                return ((Component)existingInstance).gameObject;
            }

            GameObject go = new GameObject("[AdManager]");
            
            if (adManagerType != null)
            {
                go.AddComponent(adManagerType);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create [AdManager]");
            Selection.activeGameObject = go;
            Debug.Log("[EasyAdMob] Created [AdManager] GameObject in current scene.");
            return go;
        }

        private void GenerateShowcaseScene(bool skipUnsavedScenesCheckOverride = false)
        {
            if (!Directory.Exists("Assets/EasyAdMob/Scenes"))
            {
                Directory.CreateDirectory("Assets/EasyAdMob/Scenes");
                AssetDatabase.Refresh();
            }

            string scenePath = "Assets/EasyAdMob/Scenes/EasyAdMobShowcase.unity";
            var newScene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            GameObject adManagerGo = CreateAdManagerInScene();
            ApplyAdUnitIdsToGameObject(adManagerGo); // direct - this scene isn't saved/in Build Settings yet, so the cross-scene scan can't find it
            TryApplyIDsToProjectAndScene(skipUnsavedScenesCheckOverride); // also syncs App IDs, Gradle/kotlinx toggles, and every other scene in Build Settings

            Type showcaseType = Type.GetType("EasyAdMob.EasyAdMobShowcaseUI, EasyAdMob.Runtime") ?? typeof(EasyAdMobShowcaseUI);
            Component showcaseHelper = adManagerGo.GetComponent(showcaseType);
            if (showcaseHelper == null)
            {
                showcaseHelper = adManagerGo.AddComponent(showcaseType);
            }

            GameObject canvasGo = new GameObject("Canvas");
            Canvas canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvasGo.AddComponent<CanvasScaler>();
            canvasGo.AddComponent<GraphicRaycaster>();

            if (FindObjectOfTypeCustom(typeof(EventSystem)) == null)
            {
                GameObject eventSystem = new GameObject("EventSystem");
                eventSystem.AddComponent<EventSystem>();

                Type inputSystemModuleType = Type.GetType("UnityEngine.InputSystem.UI.InputSystemUIInputModule, Unity.InputSystem");
                if (inputSystemModuleType != null)
                {
                    eventSystem.AddComponent(inputSystemModuleType);
                }
                else
                {
                    eventSystem.AddComponent<StandaloneInputModule>();
                }
            }

            GameObject panel = new GameObject("DemoPanel");
            panel.transform.SetParent(canvasGo.transform, false);
            VerticalLayoutGroup layout = panel.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 10;
            layout.childControlWidth = true;
            layout.childControlHeight = false;
            layout.childForceExpandWidth = true;
            layout.padding = new RectOffset(40, 40, 40, 40);

            RectTransform panelRect = panel.GetComponent<RectTransform>();
            panelRect.anchorMin = new Vector2(0.2f, 0.1f);
            panelRect.anchorMax = new Vector2(0.8f, 0.9f);

            CreateDemoButton(panel.transform, "Show Banner Ad", showcaseHelper, nameof(EasyAdMobShowcaseUI.ShowBanner));
            CreateDemoButton(panel.transform, "Hide Banner Ad", showcaseHelper, nameof(EasyAdMobShowcaseUI.HideBanner));
            CreateDemoButton(panel.transform, "Show Interstitial Ad", showcaseHelper, nameof(EasyAdMobShowcaseUI.ShowInterstitial));
            CreateDemoButton(panel.transform, "Show Rewarded Ad", showcaseHelper, nameof(EasyAdMobShowcaseUI.ShowRewarded));
            CreateDemoButton(panel.transform, "Show Rewarded Interstitial Ad", showcaseHelper, nameof(EasyAdMobShowcaseUI.ShowRewardedInterstitial));

            EditorSceneManager.SaveScene(newScene, scenePath);
            Debug.Log($"[EasyAdMob] Successfully created Showcase Scene at {scenePath}");
        }

        private void CreateDemoButton(Transform parent, string labelText, Component targetComponent, string methodName)
        {
            GameObject buttonGo = new GameObject(labelText);
            buttonGo.transform.SetParent(parent, false);

            Image img = buttonGo.AddComponent<Image>();
            img.color = new Color(0.2f, 0.5f, 0.9f, 1f);

            Button btn = buttonGo.AddComponent<Button>();

            LayoutElement layoutElement = buttonGo.AddComponent<LayoutElement>();
            layoutElement.preferredHeight = 50;

            GameObject textGo = new GameObject("Text");
            textGo.transform.SetParent(buttonGo.transform, false);
            Text txt = textGo.AddComponent<Text>();
            txt.text = labelText;
            txt.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            txt.alignment = TextAnchor.MiddleCenter;
            txt.color = Color.white;
            txt.fontSize = 18;

            RectTransform textRect = textGo.GetComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.sizeDelta = Vector2.zero;

            MethodInfo method = targetComponent.GetType()
                .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == 0);

            if (method != null)
            {
                UnityAction action = (UnityAction)Delegate.CreateDelegate(typeof(UnityAction), targetComponent, method);
                UnityEventTools.AddPersistentListener(btn.onClick, action);
            }
            else
            {
                Debug.LogWarning($"[EasyAdMob] Could not find parameterless method '{methodName}' on {targetComponent.GetType().Name}.");
            }
        }

        private static UnityEngine.Object FindObjectOfTypeCustom(Type type)
        {
#if UNITY_2023_1_OR_NEWER
            return FindAnyObjectByType(type);
#else
            return FindObjectOfType(type);
#endif
        }

        private bool HasScriptingDefineSymbol()
        {
            NamedBuildTarget buildTarget = NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup);
            PlayerSettings.GetScriptingDefineSymbols(buildTarget, out string[] defines);
            return defines.Contains(SCRIPTING_DEFINE_SYMBOL);
        }

        private static void AddScriptingDefineSymbol()
        {
            NamedBuildTarget buildTarget = NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup);
            PlayerSettings.GetScriptingDefineSymbols(buildTarget, out string[] defines);

            if (!defines.Contains(SCRIPTING_DEFINE_SYMBOL))
            {
                string[] newDefines = defines.Append(SCRIPTING_DEFINE_SYMBOL).ToArray();
                PlayerSettings.SetScriptingDefineSymbols(buildTarget, newDefines);
                Debug.Log($"[EasyAdMob] Added scripting define symbol: {SCRIPTING_DEFINE_SYMBOL}");
            }
        }
    }
}
#endif