using System.Linq;
using NUnit.Framework;
using RenderHeads.Media.AVProVideo;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

// LedScene 구성 검증. Window > General > Test Runner > EditMode 에서 실행.
// 씬을 추가 모드로 열어 검사하고 저장하지 않고 닫는다.
public class LedSceneTests
{
    private const string ScenePath = "Assets/1.Scene/LedScene.unity";
    private Scene scene;
    private bool openedByTest;

    [SetUp]
    public void SetUp()
    {
        scene = SceneManager.GetSceneByPath(ScenePath);
        if (!scene.isLoaded)
        {
            Assert.IsTrue(System.IO.File.Exists(ScenePath), "LedScene 파일이 없습니다. Tools > VideoSync > LED 씬 생성 을 실행하세요.");
            scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Additive);
            openedByTest = true;
        }
    }

    [TearDown]
    public void TearDown()
    {
        if (openedByTest && scene.isLoaded)
            EditorSceneManager.CloseScene(scene, true);
        openedByTest = false;
    }

    private T Find<T>() where T : Component
    {
        return scene.GetRootGameObjects()
            .SelectMany(r => r.GetComponentsInChildren<T>(true))
            .FirstOrDefault();
    }

    private static void AssertRefsAssigned(Object target)
    {
        var so = new SerializedObject(target);
        SerializedProperty prop = so.GetIterator();
        while (prop.NextVisible(true))
        {
            if (prop.propertyType == SerializedPropertyType.ObjectReference && prop.name != "m_Script")
                Assert.IsNotNull(prop.objectReferenceValue, $"{target.GetType().Name}.{prop.name} 가 연결되지 않았습니다.");
        }
    }

    [Test]
    public void SettingsPanel_ExistsAndAllRefsAssigned()
    {
        var panel = Find<LedSettingsPanel>();
        Assert.IsNotNull(panel, "LedSettingsPanel 이 씬에 없습니다 (씬이 이전 버전).");
        Assert.IsTrue(panel.gameObject.activeInHierarchy, "LedSettingsPanel 오브젝트가 꺼져 있으면 ESC 입력을 못 받습니다.");
        AssertRefsAssigned(panel);
    }

    [Test]
    public void SettingsPanel_CanReceiveClicks()
    {
        Assert.IsNotNull(Find<EventSystem>(), "EventSystem 이 없습니다.");
        Assert.IsNotNull(Find<StandaloneInputModule>(), "StandaloneInputModule 이 없습니다.");

        var panel = Find<LedSettingsPanel>();
        Assert.IsNotNull(panel.GetComponentInParent<GraphicRaycaster>(), "설정 캔버스에 GraphicRaycaster 가 없습니다.");

        Canvas settingsCanvas = panel.GetComponentInParent<Canvas>();
        Canvas videoCanvas = Find<DisplayUGUI>().canvas;
        Assert.Greater(settingsCanvas.sortingOrder, videoCanvas.sortingOrder, "설정창이 영상보다 뒤에 그려집니다.");
    }

    [Test]
    public void SettingsPanel_ToggleShowsAndHidesPanel()
    {
        var panel = Find<LedSettingsPanel>();
        var root = (GameObject)new SerializedObject(panel).FindProperty("panelRoot").objectReferenceValue;

        try
        {
            panel.SetVisible(true);
            Assert.IsTrue(root.activeSelf, "SetVisible(true) 후 패널이 보이지 않습니다.");

            var inputs = root.GetComponentsInChildren<InputField>(true);
            Assert.AreEqual(6, inputs.Length, "입력칸 수가 다릅니다.");
            Assert.IsTrue(inputs.Any(i => i.text == "3840"), "열 때 현재 설정값이 입력칸에 채워지지 않았습니다.");

            panel.SetVisible(false);
            Assert.IsFalse(root.activeSelf);
        }
        finally
        {
            root.SetActive(false);
        }
    }

    [Test]
    public void SettingsPanel_HasResetButton()
    {
        var panel = Find<LedSettingsPanel>();
        var reset = (Button)new SerializedObject(panel).FindProperty("resetButton").objectReferenceValue;
        Assert.IsNotNull(reset);
        Assert.AreEqual("초기화", reset.GetComponentInChildren<Text>(true).text);
    }

    [Test]
    public void VideoDisplay_TopLeftDefaultArea()
    {
        var display = Find<DisplayUGUI>();
        Assert.IsNotNull(display);
        Assert.IsNotNull(display.Player, "DisplayUGUI 에 MediaPlayer 가 연결되지 않았습니다.");
        Assert.IsFalse(display.NoDefaultDisplay, "NoDefaultDisplay 가 켜져 있으면 빈 순간에 로고/흰 화면이 나올 수 있습니다.");
        Assert.IsFalse(display.DisplayInEditor);

        RectTransform rt = display.rectTransform;
        Assert.AreEqual(new Vector2(0f, 1f), rt.pivot);
        Assert.AreEqual(new Vector2(0f, 1f), rt.anchorMin);
        Assert.AreEqual(Vector2.zero, rt.anchoredPosition);
        Assert.AreEqual(new Vector2(3268f, 1720f), rt.sizeDelta);

        var scaler = display.canvas.GetComponent<CanvasScaler>();
        Assert.AreEqual(new Vector2(3840f, 2160f), scaler.referenceResolution);

        AssertRefsAssigned(Find<LedVideoPlayer>());
    }

    [Test]
    public void EventSystem_NavigationOff_SoArrowsResizeVideo()
    {
        Assert.IsFalse(Find<EventSystem>().sendNavigationEvents, "방향키가 UI 선택 이동에 먹힙니다.");
    }

    [Test]
    public void Resize_Separate()
    {
        Assert.AreEqual(new Vector2Int(3269, 1720), LedSettingsPanel.Resize(3268, 1720, 1, 0, 1, false, 0f));
        Assert.AreEqual(new Vector2Int(3258, 1720), LedSettingsPanel.Resize(3268, 1720, -1, 0, 10, false, 0f));
        Assert.AreEqual(new Vector2Int(3268, 1820), LedSettingsPanel.Resize(3268, 1720, 0, 1, 100, false, 0f));
        Assert.AreEqual(new Vector2Int(3268, 1719), LedSettingsPanel.Resize(3268, 1720, 0, -1, 1, false, 0f));
        Assert.AreEqual(new Vector2Int(1, 1), LedSettingsPanel.Resize(5, 5, -1, -1, 100, false, 0f), "최소 1px");
    }

    [Test]
    public void Resize_Linked_KeepsAspect()
    {
        float aspect = 1720f / 3268f;
        // →, ↓ 모두 키우기 / ←, ↑ 모두 줄이기
        Vector2Int grow = LedSettingsPanel.Resize(3268, 1720, 1, 0, 100, true, aspect);
        Assert.AreEqual(new Vector2Int(3368, Mathf.RoundToInt(3368 * aspect)), grow);
        Assert.AreEqual(grow, LedSettingsPanel.Resize(3268, 1720, 0, 1, 100, true, aspect));
        Vector2Int shrink = LedSettingsPanel.Resize(3268, 1720, 0, -1, 100, true, aspect);
        Assert.AreEqual(new Vector2Int(3168, Mathf.RoundToInt(3168 * aspect)), shrink);

        // 여러 번 오가도 원래 크기로 돌아온다 (비율 고정이라 오차가 쌓이지 않음)
        Vector2Int size = new Vector2Int(3268, 1720);
        for (int i = 0; i < 37; i++) size = LedSettingsPanel.Resize(size.x, size.y, 1, 0, 1, true, aspect);
        for (int i = 0; i < 37; i++) size = LedSettingsPanel.Resize(size.x, size.y, -1, 0, 1, true, aspect);
        Assert.AreEqual(new Vector2Int(3268, 1720), size);
    }

    [Test]
    public void LedJson_Defaults()
    {
        var d = new LedJson();
        Assert.AreEqual(3840, d.screenWidth);
        Assert.AreEqual(2160, d.screenHeight);
        Assert.AreEqual(0, d.videoX);
        Assert.AreEqual(0, d.videoY);
        Assert.AreEqual(3268, d.videoWidth);
        Assert.AreEqual(1720, d.videoHeight);
        Assert.IsTrue(d.fullScreen);
    }
}
