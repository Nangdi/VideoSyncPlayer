using System.Collections.Generic;
using System.IO;
using System.Linq;
using RenderHeads.Media.AVProVideo;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

// LED 디스플레이용 씬(LedScene)을 만드는 에디터 도구.
// 메뉴: Tools > VideoSync > LED 씬 생성
// 씬 파일이 없거나 버전이 올라가면 컴파일 직후 자동으로 다시 만든다 (현재 열린 씬은 건드리지 않는다).
// 해상도/영상 영역 기본값은 LedJson (3840x2160 화면, 왼쪽 위 3268x1720) 이고 실행 중 ESC 설정창에서 바꾼다.
public static class LedSceneSetup
{
    private const string ScenePath = "Assets/1.Scene/LedScene.unity";
    private const string BlackTexturePath = "Assets/4.Sprite/VideoBlack.png";
    private const string LedFolder = "Assets/StreamingAssets/led";
    private const string AutoSetupDoneKey = "LedSetup.Done.v4.";

    [MenuItem("Tools/VideoSync/LED 씬 생성 (다시 만들기)")]
    public static void CreateFromMenu()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode) return;
        CreateScene();
    }

    [InitializeOnLoadMethod]
    private static void AutoCreate()
    {
        EditorApplication.delayCall += () =>
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;

            string key = AutoSetupDoneKey + Application.dataPath.GetHashCode();
            if (File.Exists(ScenePath) && EditorPrefs.GetBool(key, false)) return;

            CreateScene();
            EditorPrefs.SetBool(key, true);
        };
    }

    private static void CreateScene()
    {
        if (!Directory.Exists(LedFolder))
        {
            Directory.CreateDirectory(LedFolder);
            File.WriteAllText(Path.Combine(LedFolder, ".gitkeep"), "");
            AssetDatabase.Refresh();
        }

        var defaults = new LedJson();

        // LedScene 이 이미 열려 있으면 그 씬을 비우고 다시 채운다.
        // 아니면 현재 씬은 그대로 두고 추가 모드로 만든 뒤 저장하고 닫는다.
        Scene previousActive = SceneManager.GetActiveScene();
        Scene scene = SceneManager.GetSceneByPath(ScenePath);
        bool reuseOpenScene = scene.IsValid() && scene.isLoaded;
        if (reuseOpenScene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
                Object.DestroyImmediate(root);
        }
        else
        {
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        }
        SceneManager.SetActiveScene(scene);

        // 카메라 (검정 배경)
        var camGo = new GameObject("Main Camera", typeof(Camera), typeof(AudioListener));
        camGo.tag = "MainCamera";
        Camera cam = camGo.GetComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.black;
        cam.cullingMask = 0;

        // 영상 플레이어
        var videoGo = new GameObject("Video");
        MediaPlayer mediaPlayer = videoGo.AddComponent<MediaPlayer>();
        mediaPlayer.AutoOpen = false;
        mediaPlayer.AutoStart = false;
        mediaPlayer.Loop = true;
        LedVideoPlayer led = videoGo.AddComponent<LedVideoPlayer>();

        // 영상 캔버스: 화면 해상도 기준 좌표계 (런타임에 led.json 값으로 다시 맞춘다)
        var canvasGo = new GameObject("VideoCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        canvasGo.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
        CanvasScaler scaler = canvasGo.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(defaults.screenWidth, defaults.screenHeight);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 0.5f;

        // 영상 출력: 왼쪽 위 기준
        var displayGo = new GameObject("VideoDisplay", typeof(RectTransform), typeof(CanvasRenderer));
        displayGo.transform.SetParent(canvasGo.transform, false);
        RectTransform rt = displayGo.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(0f, 1f);
        rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(defaults.videoX, -defaults.videoY);
        rt.sizeDelta = new Vector2(defaults.videoWidth, defaults.videoHeight);
        DisplayUGUI display = displayGo.AddComponent<DisplayUGUI>();
        display.Player = mediaPlayer;
        display.ScaleMode = ScaleMode.StretchToFill;
        display.NoDefaultDisplay = false;
        display.DisplayInEditor = false;
        var black = AssetDatabase.LoadAssetAtPath<Texture>(BlackTexturePath);
        if (black != null) display.DefaultTexture = black;
        display.raycastTarget = false;
        display.color = Color.white;

        SetRefs(led, ("mediaPlayer", mediaPlayer), ("videoScaler", scaler), ("videoRect", rt));

        BuildSettingsPanel(led);

        EditorSceneManager.SaveScene(scene, ScenePath);

        if (previousActive.IsValid() && previousActive.isLoaded && previousActive != scene)
        {
            SceneManager.SetActiveScene(previousActive);
            if (!reuseOpenScene)
                EditorSceneManager.CloseScene(scene, true);
        }

        AddToBuildSettings();
        Debug.Log($"[LedSetup] {ScenePath} 생성 완료. 영상은 StreamingAssets/led 폴더에 넣으세요. 실행 중 ESC = 설정창.");
    }

    // ESC 설정창: 별도 캔버스(1920x1080 기준)에 해상도/영상 영역 입력칸과 버튼을 만든다.
    private static void BuildSettingsPanel(LedVideoPlayer led)
    {
        var es = new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
        es.GetComponent<EventSystem>().sendNavigationEvents = false; // 방향키는 영상 크기 조절용

        var canvasGo = new GameObject("SettingsCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        Canvas canvas = canvasGo.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 100;
        CanvasScaler scaler = canvasGo.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        DefaultControls.Resources res = BuildUiResources();

        GameObject panel = DefaultControls.CreatePanel(res);
        panel.name = "Panel";
        panel.transform.SetParent(canvasGo.transform, false);
        RectTransform panelRect = panel.GetComponent<RectTransform>();
        panelRect.anchorMin = panelRect.anchorMax = new Vector2(0.5f, 0.5f);
        panelRect.pivot = new Vector2(0.5f, 0.5f);
        panelRect.sizeDelta = new Vector2(560f, 680f);
        panel.GetComponent<Image>().color = new Color(0.1f, 0.1f, 0.1f, 0.92f);
        var vGroup = panel.AddComponent<VerticalLayoutGroup>();
        vGroup.padding = new RectOffset(24, 24, 20, 20);
        vGroup.spacing = 10f;
        vGroup.childControlWidth = true;
        vGroup.childControlHeight = true;
        vGroup.childForceExpandWidth = true;
        vGroup.childForceExpandHeight = false;

        AddTitle(panel.transform, res, "LED 설정 (ESC)");
        InputField sw = AddIntRow(panel.transform, res, "화면 가로");
        InputField sh = AddIntRow(panel.transform, res, "화면 세로");
        Toggle full = AddToggleRow(panel.transform, res, "전체화면");
        InputField vx = AddIntRow(panel.transform, res, "영상 X");
        InputField vy = AddIntRow(panel.transform, res, "영상 Y");
        InputField vw = AddIntRow(panel.transform, res, "영상 가로");
        InputField vh = AddIntRow(panel.transform, res, "영상 세로");
        Toggle link = AddToggleRow(panel.transform, res, "가로세로 같이");
        AddHelp(panel.transform, res,
            "방향키: 영상 크기 조절 (왼쪽 위 고정)\n" +
            "  따로 → ←→ 가로, ↑↓ 세로 / 같이 → 비율 유지 (→↓ 키움, ←↑ 줄임)\n" +
            "  Shift ×10, Ctrl ×100 · 키를 떼면 자동 저장");

        GameObject buttonRow = AddRow(panel.transform, "Buttons", 44f);
        Button apply = AddButton(buttonRow.transform, res, "적용");
        Button reset = AddButton(buttonRow.transform, res, "초기화");
        Button close = AddButton(buttonRow.transform, res, "닫기");
        Button quit = AddButton(buttonRow.transform, res, "종료");

        var panelUi = canvasGo.AddComponent<LedSettingsPanel>();
        SetRefs(panelUi,
            ("player", led), ("panelRoot", panel),
            ("screenWidth", sw), ("screenHeight", sh), ("fullScreen", full),
            ("videoX", vx), ("videoY", vy), ("videoWidth", vw), ("videoHeight", vh), ("linkAspect", link),
            ("applyButton", apply), ("resetButton", reset), ("closeButton", close), ("quitButton", quit));

        panel.SetActive(false);
    }

    private static void AddTitle(Transform parent, DefaultControls.Resources res, string text)
    {
        GameObject go = DefaultControls.CreateText(res);
        go.name = "Title";
        go.transform.SetParent(parent, false);
        Text t = go.GetComponent<Text>();
        t.text = text;
        t.fontSize = 24;
        t.fontStyle = FontStyle.Bold;
        t.color = Color.white;
        t.alignment = TextAnchor.MiddleCenter;
        go.AddComponent<LayoutElement>().minHeight = 40f;
    }

    private static void AddHelp(Transform parent, DefaultControls.Resources res, string text)
    {
        GameObject go = DefaultControls.CreateText(res);
        go.name = "Help";
        go.transform.SetParent(parent, false);
        Text t = go.GetComponent<Text>();
        t.text = text;
        t.fontSize = 14;
        t.color = new Color(0.75f, 0.75f, 0.75f);
        t.alignment = TextAnchor.UpperLeft;
        go.AddComponent<LayoutElement>().minHeight = 60f;
    }

    private static GameObject AddRow(Transform parent, string name, float height)
    {
        var row = new GameObject(name, typeof(RectTransform));
        row.transform.SetParent(parent, false);
        row.AddComponent<LayoutElement>().minHeight = height;
        var h = row.AddComponent<HorizontalLayoutGroup>();
        h.spacing = 10f;
        h.childAlignment = TextAnchor.MiddleLeft;
        h.childControlWidth = true;
        h.childControlHeight = true;
        h.childForceExpandWidth = false;
        h.childForceExpandHeight = true;
        return row;
    }

    private static void AddLabel(Transform row, DefaultControls.Resources res, string text)
    {
        GameObject go = DefaultControls.CreateText(res);
        go.name = "Label";
        go.transform.SetParent(row, false);
        Text t = go.GetComponent<Text>();
        t.text = text;
        t.fontSize = 18;
        t.color = Color.white;
        t.alignment = TextAnchor.MiddleLeft;
        go.AddComponent<LayoutElement>().preferredWidth = 140f;
    }

    private static InputField AddIntRow(Transform parent, DefaultControls.Resources res, string label)
    {
        GameObject row = AddRow(parent, label, 38f);
        AddLabel(row.transform, res, label);

        GameObject go = DefaultControls.CreateInputField(res);
        go.name = "Input";
        go.transform.SetParent(row.transform, false);
        go.AddComponent<LayoutElement>().flexibleWidth = 1f;
        InputField field = go.GetComponent<InputField>();
        field.contentType = InputField.ContentType.IntegerNumber;
        field.textComponent.fontSize = 18;
        return field;
    }

    private static Toggle AddToggleRow(Transform parent, DefaultControls.Resources res, string label)
    {
        GameObject row = AddRow(parent, label, 38f);
        AddLabel(row.transform, res, label);

        GameObject go = DefaultControls.CreateToggle(res);
        go.name = "Toggle";
        go.transform.SetParent(row.transform, false);
        go.AddComponent<LayoutElement>().flexibleWidth = 1f;
        Text t = go.GetComponentInChildren<Text>();
        if (t != null) t.text = "";
        return go.GetComponent<Toggle>();
    }

    private static Button AddButton(Transform row, DefaultControls.Resources res, string text)
    {
        GameObject go = DefaultControls.CreateButton(res);
        go.name = text;
        go.transform.SetParent(row, false);
        go.AddComponent<LayoutElement>().flexibleWidth = 1f;
        Text t = go.GetComponentInChildren<Text>();
        t.text = text;
        t.fontSize = 18;
        return go.GetComponent<Button>();
    }

    private static DefaultControls.Resources BuildUiResources()
    {
        return new DefaultControls.Resources
        {
            standard = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd"),
            background = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Background.psd"),
            inputField = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/InputFieldBackground.psd"),
            knob = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Knob.psd"),
            checkmark = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Checkmark.psd"),
            dropdown = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/DropdownArrow.psd"),
            mask = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UIMask.psd"),
        };
    }

    // [SerializeField] private 필드에 참조를 넣는다.
    private static void SetRefs(Object target, params (string field, Object value)[] refs)
    {
        var so = new SerializedObject(target);
        foreach (var (field, value) in refs)
        {
            SerializedProperty prop = so.FindProperty(field);
            if (prop == null)
            {
                Debug.LogWarning($"[LedSetup] {target.GetType().Name} 에 '{field}' 필드가 없습니다.");
                continue;
            }
            prop.objectReferenceValue = value;
        }
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void AddToBuildSettings()
    {
        List<EditorBuildSettingsScene> scenes = EditorBuildSettings.scenes.ToList();
        if (scenes.Any(s => s.path == ScenePath)) return;
        scenes.Add(new EditorBuildSettingsScene(ScenePath, true));
        EditorBuildSettings.scenes = scenes.ToArray();
    }
}
