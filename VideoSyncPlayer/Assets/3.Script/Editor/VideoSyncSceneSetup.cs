using RenderHeads.Media.AVProVideo;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

// StartScene 에 영상 동기 재생에 필요한 오브젝트들을 자동으로 만들어 넣는 에디터 도구.
// 메뉴: Tools > VideoSync > 씬 자동 세팅 (StartScene)
// 이미 있는 오브젝트/컴포넌트는 재사용하므로 여러 번 실행해도 안전하다.
// 처음 한 번은 스크립트 컴파일 직후 StartScene 이 열려 있으면 자동으로 실행된다 (플레이 모드 중에는 건너뛴다).
public static class VideoSyncSceneSetup
{
    private const string ScenePath = "Assets/1.Scene/StartScene.unity";
    private const string AutoSetupDoneKey = "VideoSync.AutoSetupDone.v3.";
    private const string BlackTexturePath = "Assets/4.Sprite/VideoBlack.png";

    [MenuItem("Tools/VideoSync/씬 자동 세팅 (StartScene)")]
    public static void SetupFromMenu()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            Debug.LogWarning("[VideoSyncSetup] 플레이 모드에서는 실행할 수 없습니다.");
            return;
        }

        Scene scene = SceneManager.GetActiveScene();
        if (scene.path != ScenePath)
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;
            scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        }

        Setup(scene);
    }

    // 컴파일 직후 StartScene 이 열려 있으면 (버전당) 한 번 자동 실행한다. Setup 은 여러 번 돌아도 안전하다.
    [InitializeOnLoadMethod]
    private static void AutoSetupOnce()
    {
        EditorApplication.delayCall += () =>
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;

            string key = AutoSetupDoneKey + Application.dataPath.GetHashCode();
            if (EditorPrefs.GetBool(key, false)) return;

            Scene scene = SceneManager.GetActiveScene();
            if (scene.path != ScenePath) return;

            Setup(scene);
            EditorPrefs.SetBool(key, true);
        };
    }

    private static void Setup(Scene scene)
    {
        // 1) 설정/네트워크 매니저
        GameObject jsonGo = FindOrCreate("JsonManager");
        GetOrAdd<JsonManager>(jsonGo);

        GameObject networkGo = FindOrCreate("Network");
        TcpClientManager clientManager = GetOrAdd<TcpClientManager>(networkGo);
        SetBool(clientManager, "enableKeyboardTest", false); // T 키 테스트 송신은 동기 프로토콜과 무관하므로 끈다
        GetOrAdd<TcpServerManager>(networkGo);

        // 2) 영상 플레이어 (AVPro MediaPlayer + 동기 래퍼)
        GameObject videoGo = FindOrCreate("Video");
        MediaPlayer mediaPlayer = GetOrAdd<MediaPlayer>(videoGo);
        mediaPlayer.AutoOpen = false;
        mediaPlayer.AutoStart = false;
        mediaPlayer.Loop = true;
        SyncVideoPlayer syncPlayer = GetOrAdd<SyncVideoPlayer>(videoGo);
        SetObjectReference(syncPlayer, "mediaPlayer", mediaPlayer);

        // 3) 전체 화면 출력 캔버스 (설정창보다 뒤에 그려지도록 sortingOrder 를 낮춘다)
        //    주의: DisplayUGUI 를 AddComponent 로 붙이면 CanvasRenderer 가 자동으로 딸려오지 않아
        //    아무것도 그려지지 않으므로 아래에서 CanvasRenderer 를 명시적으로 추가한다.
        GameObject canvasGo = GameObject.Find("VideoCanvas");
        if (canvasGo == null)
        {
            canvasGo = new GameObject("VideoCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            Undo.RegisterCreatedObjectUndo(canvasGo, "Create VideoCanvas");
        }
        Canvas canvas = GetOrAdd<Canvas>(canvasGo);
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = -10;
        GetOrAdd<CanvasScaler>(canvasGo);
        canvasGo.transform.localScale = Vector3.one;
        canvasGo.transform.localPosition = Vector3.zero;

        GameObject displayGo = FindOrCreateChild(canvasGo.transform, "VideoDisplay");
        RectTransform displayRect = GetOrAdd<RectTransform>(displayGo);
        displayRect.anchorMin = Vector2.zero;
        displayRect.anchorMax = Vector2.one;
        displayRect.offsetMin = Vector2.zero;
        displayRect.offsetMax = Vector2.zero;
        displayRect.localScale = Vector3.one;
        GetOrAdd<CanvasRenderer>(displayGo);
        DisplayUGUI display = GetOrAdd<DisplayUGUI>(displayGo);
        display.Player = mediaPlayer;
        display.ScaleMode = ScaleMode.StretchToFill;
        display.NoDefaultDisplay = false;   // 영상 없을 때 DefaultTexture(검정) 표시
        display.DisplayInEditor = false;    // 에디터에서 AVPro 아이콘 표시 안 함
        var black = AssetDatabase.LoadAssetAtPath<Texture>(BlackTexturePath);
        if (black != null)
            display.DefaultTexture = black;
        else
            Debug.LogWarning($"[VideoSyncSetup] {BlackTexturePath} 가 없어 기본 텍스처를 비워둡니다 (런타임에는 검정으로 대체됨).");
        display.raycastTarget = false;
        display.color = Color.white;

        // 4) 카메라 배경을 검정으로 (영상 로딩 중 스카이박스가 비치지 않게)
        Camera cam = Camera.main;
        if (cam != null)
        {
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
        }

        // 5) 설정창에 영상 선택 드롭다운 + 상태 표시 추가
        Text statusText = null;
        SettingsPanelUI settings = Object.FindObjectOfType<SettingsPanelUI>();
        GameObject panelRoot = settings != null ? GetObjectReference<GameObject>(settings, "panelRoot") : null;
        if (panelRoot != null)
            statusText = SetupSettingsPanel(panelRoot.transform);
        else
            Debug.LogWarning("[VideoSyncSetup] SettingsPanelUI / panelRoot 를 찾지 못해 설정창 항목은 건너뜁니다.");

        // 6) 동기 컨트롤러
        GameObject syncGo = FindOrCreate("VideoSync");
        VideoSyncController controller = GetOrAdd<VideoSyncController>(syncGo);
        SetObjectReference(controller, "player", syncPlayer);
        SetObjectReference(controller, "statusText", statusText);

        EditorSceneManager.MarkSceneDirty(scene);
        EditorSceneManager.SaveScene(scene);
        Debug.Log("[VideoSyncSetup] StartScene 세팅 완료 (JsonManager, Network, Video, VideoCanvas, VideoSync, 설정창 드롭다운)");
    }

    // 설정창(VerticalLayoutGroup) 안에 "영상 선택" 행과 상태 텍스트를 만든다.
    private static Text SetupSettingsPanel(Transform panel)
    {
        // 항목이 늘어나므로 패널을 조금 키운다.
        var panelRect = panel as RectTransform;
        if (panelRect != null && panelRect.sizeDelta.y < 440f)
            panelRect.sizeDelta = new Vector2(Mathf.Max(480f, panelRect.sizeDelta.x), 440f);

        DefaultControls.Resources res = BuildUiResources();

        // 이전 버전이 만들었던 안내 문구는 더 이상 쓰지 않으므로 정리한다.
        Transform leftover = panel.Find("VideoHint");
        if (leftover != null)
            Undo.DestroyObjectImmediate(leftover.gameObject);

        // --- 영상 선택 행: [라벨][드롭다운]
        GameObject row = FindOrCreateChild(panel, "VideoSelectRow");
        GetOrAdd<RectTransform>(row);
        LayoutElement rowLayout = GetOrAdd<LayoutElement>(row);
        rowLayout.minHeight = 32f;
        HorizontalLayoutGroup hGroup = GetOrAdd<HorizontalLayoutGroup>(row);
        hGroup.spacing = 10f;
        hGroup.childAlignment = TextAnchor.MiddleLeft;
        hGroup.childControlWidth = true;
        hGroup.childControlHeight = true;
        hGroup.childForceExpandWidth = false;
        hGroup.childForceExpandHeight = true;

        Text label = FindChildComponent<Text>(row.transform, "Label");
        if (label == null)
        {
            GameObject labelGo = DefaultControls.CreateText(res);
            labelGo.name = "Label";
            labelGo.transform.SetParent(row.transform, false);
            label = labelGo.GetComponent<Text>();
        }
        label.text = "영상 선택";
        label.fontSize = 18;
        label.alignment = TextAnchor.MiddleLeft;
        label.color = Color.white;
        GetOrAdd<LayoutElement>(label.gameObject).preferredWidth = 110f;

        Dropdown dropdown = FindChildComponent<Dropdown>(row.transform, "Dropdown");
        if (dropdown == null)
        {
            GameObject dropdownGo = DefaultControls.CreateDropdown(res);
            dropdownGo.name = "Dropdown";
            dropdownGo.transform.SetParent(row.transform, false);
            dropdown = dropdownGo.GetComponent<Dropdown>();
        }
        dropdown.ClearOptions(); // 실제 옵션은 VideoSelectUI 가 런타임에 폴더 목록으로 채운다
        GetOrAdd<LayoutElement>(dropdown.gameObject).flexibleWidth = 1f;

        // --- 연결/재생 상태
        Text status = FindChildComponent<Text>(panel, "SyncStatus");
        if (status == null)
        {
            GameObject statusGo = DefaultControls.CreateText(res);
            statusGo.name = "SyncStatus";
            statusGo.transform.SetParent(panel, false);
            status = statusGo.GetComponent<Text>();
        }
        status.text = "-";
        status.fontSize = 13;
        status.color = new Color(0.8f, 0.8f, 0.8f);
        status.alignment = TextAnchor.UpperLeft;
        GetOrAdd<LayoutElement>(status.gameObject).minHeight = 54f;

        // --- 루프 재동기화: [라벨][토글] [라벨][대기 시간 입력]
        GameObject loopRow = SetupLoopResyncRow(panel, res);

        // 순서: 기존 항목들 다음에 영상 선택 → 루프 재동기화 → 상태
        row.transform.SetAsLastSibling();
        loopRow.transform.SetAsLastSibling();
        status.transform.SetAsLastSibling();

        VideoSelectUI selectUi = GetOrAdd<VideoSelectUI>(row);
        SetObjectReference(selectUi, "dropdown", dropdown);

        return status;
    }

    private static GameObject SetupLoopResyncRow(Transform panel, DefaultControls.Resources res)
    {
        GameObject row = FindOrCreateChild(panel, "LoopResyncRow");
        GetOrAdd<RectTransform>(row);
        GetOrAdd<LayoutElement>(row).minHeight = 32f;
        HorizontalLayoutGroup group = GetOrAdd<HorizontalLayoutGroup>(row);
        group.spacing = 10f;
        group.childAlignment = TextAnchor.MiddleLeft;
        group.childControlWidth = true;
        group.childControlHeight = true;
        group.childForceExpandWidth = false;
        group.childForceExpandHeight = true;

        Text enableLabel = GetOrCreateRowLabel(row.transform, "EnableLabel", res);
        enableLabel.text = "루프마다 재동기화";
        GetOrAdd<LayoutElement>(enableLabel.gameObject).preferredWidth = 150f;

        Toggle toggle = FindChildComponent<Toggle>(row.transform, "EnableToggle");
        if (toggle == null)
        {
            GameObject toggleGo = DefaultControls.CreateToggle(res);
            toggleGo.name = "EnableToggle";
            toggleGo.transform.SetParent(row.transform, false);
            toggle = toggleGo.GetComponent<Toggle>();
            Transform toggleLabel = toggleGo.transform.Find("Label");
            if (toggleLabel != null)
                Undo.DestroyObjectImmediate(toggleLabel.gameObject);
        }
        GetOrAdd<LayoutElement>(toggle.gameObject).preferredWidth = 24f;

        Text timeoutLabel = GetOrCreateRowLabel(row.transform, "TimeoutLabel", res);
        timeoutLabel.text = "대기 시간(초)";
        GetOrAdd<LayoutElement>(timeoutLabel.gameObject).preferredWidth = 110f;

        InputField input = FindChildComponent<InputField>(row.transform, "TimeoutInput");
        if (input == null)
        {
            GameObject inputGo = DefaultControls.CreateInputField(res);
            inputGo.name = "TimeoutInput";
            inputGo.transform.SetParent(row.transform, false);
            input = inputGo.GetComponent<InputField>();
        }
        input.contentType = InputField.ContentType.DecimalNumber;
        GetOrAdd<LayoutElement>(input.gameObject).flexibleWidth = 1f;

        LoopResyncSettingsUI ui = GetOrAdd<LoopResyncSettingsUI>(row);
        SetObjectReference(ui, "enabledToggle", toggle);
        SetObjectReference(ui, "timeoutInput", input);
        return row;
    }

    private static Text GetOrCreateRowLabel(Transform row, string name, DefaultControls.Resources res)
    {
        Text label = FindChildComponent<Text>(row, name);
        if (label == null)
        {
            GameObject labelGo = DefaultControls.CreateText(res);
            labelGo.name = name;
            labelGo.transform.SetParent(row, false);
            label = labelGo.GetComponent<Text>();
        }
        label.fontSize = 18;
        label.alignment = TextAnchor.MiddleLeft;
        label.color = Color.white;
        return label;
    }

    // DefaultControls 가 쓰는 기본 UI 스프라이트 묶음.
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

    // ------------------------------------------------------------ 유틸

    private static GameObject FindOrCreate(string name)
    {
        GameObject go = GameObject.Find(name);
        if (go == null)
        {
            go = new GameObject(name);
            Undo.RegisterCreatedObjectUndo(go, "Create " + name);
        }
        return go;
    }

    private static GameObject FindOrCreateChild(Transform parent, string name)
    {
        Transform child = parent.Find(name);
        if (child != null)
            return child.gameObject;

        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        Undo.RegisterCreatedObjectUndo(go, "Create " + name);
        return go;
    }

    private static T FindChildComponent<T>(Transform parent, string name) where T : Component
    {
        Transform child = parent.Find(name);
        return child != null ? child.GetComponent<T>() : null;
    }

    private static T GetOrAdd<T>(GameObject go) where T : Component
    {
        T c = go.GetComponent<T>();
        return c != null ? c : Undo.AddComponent<T>(go);
    }

    // [SerializeField] private 필드에 참조를 넣는다.
    private static void SetObjectReference(Object target, string fieldName, Object value)
    {
        var so = new SerializedObject(target);
        SerializedProperty prop = so.FindProperty(fieldName);
        if (prop == null)
        {
            Debug.LogWarning($"[VideoSyncSetup] {target.GetType().Name} 에 '{fieldName}' 필드가 없습니다.");
            return;
        }
        prop.objectReferenceValue = value;
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void SetBool(Object target, string fieldName, bool value)
    {
        var so = new SerializedObject(target);
        SerializedProperty prop = so.FindProperty(fieldName);
        if (prop == null) return;
        prop.boolValue = value;
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    private static T GetObjectReference<T>(Object target, string fieldName) where T : Object
    {
        var so = new SerializedObject(target);
        SerializedProperty prop = so.FindProperty(fieldName);
        return prop != null ? prop.objectReferenceValue as T : null;
    }
}
