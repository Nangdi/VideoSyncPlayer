using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

// LedScene 의 ESC 설정창. 해상도/전체화면/영상 영역을 입력하고 [적용] 하면 즉시 반영 + led.json 저장.
// 설정창이 열려 있는 동안 방향키로 영상 크기를 실시간 조절한다 (왼쪽 위 고정, 오른쪽 아래 모서리가 이동).
//  - 가로세로 따로: ←→ 가로, ↑↓ 세로
//  - 가로세로 같이: 비율을 유지하며 →/↓ 키우기, ←/↑ 줄이기
//  - Shift 를 누르면 10px, Ctrl 을 누르면 100px 씩. 키를 떼면 led.json 에 저장.
// UI 오브젝트는 LedSceneSetup 이 씬에 만들어 연결한다.
public class LedSettingsPanel : MonoBehaviour
{
    private const float RepeatDelay = 0.35f;
    private const float RepeatInterval = 0.03f;

    [SerializeField] private LedVideoPlayer player;
    [SerializeField] private GameObject panelRoot;
    [SerializeField] private KeyCode toggleKey = KeyCode.Escape;

    [Header("입력")]
    [SerializeField] private InputField screenWidth;
    [SerializeField] private InputField screenHeight;
    [SerializeField] private Toggle fullScreen;
    [SerializeField] private InputField videoX;
    [SerializeField] private InputField videoY;
    [SerializeField] private InputField videoWidth;
    [SerializeField] private InputField videoHeight;
    [Tooltip("켜면 방향키로 가로세로를 비율 유지하며 함께 조절한다.")]
    [SerializeField] private Toggle linkAspect;

    [Header("버튼")]
    [SerializeField] private Button applyButton;
    [SerializeField] private Button resetButton;
    [SerializeField] private Button closeButton;
    [SerializeField] private Button quitButton;

    // 가로세로 같이 조절할 때 기준 비율 (세로/가로). 반올림 오차가 쌓이지 않도록 고정해 둔다.
    private float aspect = 1720f / 3268f;
    private float nextRepeatAt;
    private bool arrowHeld;

    private void Start()
    {
        if (player == null)
            player = FindObjectOfType<LedVideoPlayer>();

        if (applyButton != null) applyButton.onClick.AddListener(OnApply);
        if (resetButton != null) resetButton.onClick.AddListener(OnReset);
        if (closeButton != null) closeButton.onClick.AddListener(() => SetVisible(false));
        if (quitButton != null) quitButton.onClick.AddListener(Application.Quit);
        if (linkAspect != null) linkAspect.onValueChanged.AddListener(OnLinkChanged);

        // 방향키가 UI 선택 이동에 쓰이지 않도록 내비게이션을 끈다.
        if (EventSystem.current != null)
            EventSystem.current.sendNavigationEvents = false;

        SetVisible(false);
    }

    private void Update()
    {
        if (Input.GetKeyDown(toggleKey) && panelRoot != null)
            SetVisible(!panelRoot.activeSelf);

        if (panelRoot != null && panelRoot.activeSelf)
            HandleArrowKeys();
    }

    public void SetVisible(bool show)
    {
        if (panelRoot != null)
            panelRoot.SetActive(show);
        if (show)
            SyncFromData();
        Cursor.visible = show;
    }

    // ---------------------------------------------------------------- 방향키 조절

    private void HandleArrowKeys()
    {
        if (player == null) return;

        // 입력칸에 커서가 있을 때는 방향키가 글자 이동용이므로 건드리지 않는다.
        GameObject selected = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
        if (selected != null && selected.GetComponent<InputField>() is InputField f && f.isFocused)
            return;

        int dx = (Input.GetKey(KeyCode.RightArrow) ? 1 : 0) - (Input.GetKey(KeyCode.LeftArrow) ? 1 : 0);
        int dy = (Input.GetKey(KeyCode.DownArrow) ? 1 : 0) - (Input.GetKey(KeyCode.UpArrow) ? 1 : 0);

        if (dx == 0 && dy == 0)
        {
            if (arrowHeld)
            {
                arrowHeld = false;
                player.Save();
            }
            return;
        }

        // 처음 누른 순간 한 번, 계속 누르고 있으면 잠깐 뒤부터 반복.
        bool pressedNow = Input.GetKeyDown(KeyCode.RightArrow) || Input.GetKeyDown(KeyCode.LeftArrow) ||
                          Input.GetKeyDown(KeyCode.DownArrow) || Input.GetKeyDown(KeyCode.UpArrow);
        if (pressedNow)
            nextRepeatAt = Time.unscaledTime + RepeatDelay;
        else if (Time.unscaledTime < nextRepeatAt)
            return;
        else
            nextRepeatAt = Time.unscaledTime + RepeatInterval;

        arrowHeld = true;

        int step = 1;
        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) step = 10;
        if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) step = 100;

        LedJson s = player.Settings;
        bool linked = linkAspect != null && linkAspect.isOn;
        Vector2Int size = Resize(s.videoWidth, s.videoHeight, dx, dy, step, linked, aspect);
        s.videoWidth = size.x;
        s.videoHeight = size.y;
        player.ApplyVideoRect();

        Set(videoWidth, s.videoWidth);
        Set(videoHeight, s.videoHeight);
    }

    // 방향키 한 번에 해당하는 새 크기. dx: → +1 / ← -1, dy: ↓ +1 / ↑ -1.
    // linked 면 가로를 기준으로 키우고 세로는 aspect(세로/가로) 비율로 맞춘다.
    public static Vector2Int Resize(int width, int height, int dx, int dy, int step, bool linked, float aspect)
    {
        if (linked)
        {
            int dir = dx != 0 ? dx : dy;
            int w = Mathf.Max(1, width + dir * step);
            int h = Mathf.Max(1, Mathf.RoundToInt(w * aspect));
            return new Vector2Int(w, h);
        }

        return new Vector2Int(Mathf.Max(1, width + dx * step), Mathf.Max(1, height + dy * step));
    }

    private void OnLinkChanged(bool on)
    {
        if (player == null) return;
        LedJson s = player.Settings;
        s.linkAspect = on;
        if (on && s.videoWidth > 0)
            aspect = (float)s.videoHeight / s.videoWidth;
        player.Save();
    }

    // ---------------------------------------------------------------- 입력칸

    private void SyncFromData()
    {
        if (player == null) return;
        LedJson s = player.Settings;
        Set(screenWidth, s.screenWidth);
        Set(screenHeight, s.screenHeight);
        Set(videoX, s.videoX);
        Set(videoY, s.videoY);
        Set(videoWidth, s.videoWidth);
        Set(videoHeight, s.videoHeight);
        if (fullScreen != null) fullScreen.isOn = s.fullScreen;
        if (linkAspect != null) linkAspect.SetIsOnWithoutNotify(s.linkAspect);
        if (s.videoWidth > 0)
            aspect = (float)s.videoHeight / s.videoWidth;
    }

    private void OnApply()
    {
        if (player == null) return;
        LedJson s = player.Settings;
        s.screenWidth = Get(screenWidth, s.screenWidth);
        s.screenHeight = Get(screenHeight, s.screenHeight);
        s.videoX = Get(videoX, s.videoX);
        s.videoY = Get(videoY, s.videoY);
        s.videoWidth = Get(videoWidth, s.videoWidth);
        s.videoHeight = Get(videoHeight, s.videoHeight);
        if (fullScreen != null) s.fullScreen = fullScreen.isOn;
        if (linkAspect != null) s.linkAspect = linkAspect.isOn;

        player.Apply(s, save: true);
        SyncFromData(); // 보정된 값(최소 1 등) 다시 표시
    }

    private void OnReset()
    {
        if (player == null) return;
        player.ResetToDefaults();
        SyncFromData();
    }

    private static void Set(InputField field, int value)
    {
        if (field != null) field.text = value.ToString();
    }

    private static int Get(InputField field, int fallback)
    {
        return field != null && int.TryParse(field.text, out int v) ? v : fallback;
    }
}
