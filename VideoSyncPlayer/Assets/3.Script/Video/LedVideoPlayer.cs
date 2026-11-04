using System;
using System.IO;
using RenderHeads.Media.AVProVideo;
using UnityEngine;
using UnityEngine.UI;

// LED 디스플레이용 단독 루프 재생기 (LedScene).
// - StreamingAssets/led.json 의 해상도로 화면을 맞추고, 영상 영역(왼쪽 위 기준)을 배치한다.
// - 영상 폴더 안의 첫 번째 영상(이름순)을 AVPro 로 무한 반복 재생한다.
// 설정은 LedSettingsPanel(ESC)에서 바꾸고 Apply 로 즉시 반영한다.
public class LedVideoPlayer : MonoBehaviour
{
    [SerializeField] private MediaPlayer mediaPlayer;
    [Tooltip("영상 캔버스의 CanvasScaler. 기준 해상도를 화면 해상도와 같게 맞춰 좌표를 픽셀 단위로 쓴다.")]
    [SerializeField] private CanvasScaler videoScaler;
    [SerializeField] private RectTransform videoRect;

    private static readonly string[] VideoExtensions = { ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v" };

    public LedJson Settings { get; private set; } = new LedJson();
    private string settingsPath;
    private string openedPath;

    private void Awake()
    {
        settingsPath = Path.Combine(Application.streamingAssetsPath, "led.json");
        Settings = JsonManager.LoadData(settingsPath, new LedJson());

        if (mediaPlayer == null)
            mediaPlayer = GetComponent<MediaPlayer>();
        if (mediaPlayer == null)
        {
            Debug.LogError("[LED] MediaPlayer 를 찾을 수 없습니다.", this);
            return;
        }

        mediaPlayer.AutoOpen = false;
        mediaPlayer.AutoStart = false;
        mediaPlayer.Loop = true;
        mediaPlayer.Events.AddListener(OnMediaPlayerEvent);

        // 텍스처가 잠깐 비는 순간(열기 직후, 루프 경계)에 AVPro 아이콘/흰 화면 대신 검정이 나오게 한다.
        foreach (var display in FindObjectsOfType<DisplayUGUI>(true))
        {
            if (display.Player != mediaPlayer) continue;
            display.NoDefaultDisplay = false;
            display.DisplayInEditor = false;
            if (display.DefaultTexture == null)
                display.DefaultTexture = Texture2D.blackTexture;
        }
    }

    private void Start()
    {
        Apply(Settings, save: false);
    }

    private void OnDestroy()
    {
        if (mediaPlayer != null)
            mediaPlayer.Events.RemoveListener(OnMediaPlayerEvent);
    }

    // 해상도/영상 영역/영상 파일을 반영한다. save 면 led.json 에도 저장.
    public void Apply(LedJson s, bool save)
    {
        Settings = s;

        s.screenWidth = Mathf.Max(1, s.screenWidth);
        s.screenHeight = Mathf.Max(1, s.screenHeight);
        s.videoWidth = Mathf.Max(1, s.videoWidth);
        s.videoHeight = Mathf.Max(1, s.videoHeight);

        Screen.SetResolution(s.screenWidth, s.screenHeight,
            s.fullScreen ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed);

        if (videoScaler != null)
        {
            videoScaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            videoScaler.referenceResolution = new Vector2(s.screenWidth, s.screenHeight);
        }

        ApplyVideoRect();

        if (mediaPlayer != null)
        {
            mediaPlayer.AudioMuted = !s.audioEnabled;
            OpenVideo(s);
        }

        if (save)
            JsonManager.SaveData(s, settingsPath);

        Debug.Log($"[LED] 적용 screen={s.screenWidth}x{s.screenHeight} full={s.fullScreen} " +
                  $"video=({s.videoX},{s.videoY}) {s.videoWidth}x{s.videoHeight}");
    }

    // 현재 Settings 의 영상 영역(왼쪽 위 기준)만 반영한다. 방향키 조절처럼 자주 부를 때 쓴다.
    public void ApplyVideoRect()
    {
        if (videoRect == null) return;
        LedJson s = Settings;
        s.videoWidth = Mathf.Max(1, s.videoWidth);
        s.videoHeight = Mathf.Max(1, s.videoHeight);
        videoRect.anchorMin = new Vector2(0f, 1f);
        videoRect.anchorMax = new Vector2(0f, 1f);
        videoRect.pivot = new Vector2(0f, 1f);
        videoRect.anchoredPosition = new Vector2(s.videoX, -s.videoY);
        videoRect.sizeDelta = new Vector2(s.videoWidth, s.videoHeight);
    }

    public void Save()
    {
        if (!string.IsNullOrEmpty(settingsPath))
            JsonManager.SaveData(Settings, settingsPath);
    }

    // 모든 값을 기본값(LedJson 초기값)으로 되돌리고 저장한다.
    public void ResetToDefaults()
    {
        Apply(new LedJson(), save: true);
    }

    // 영상 경로가 바뀌었을 때만 다시 연다 (해상도만 바꿀 때 재생이 끊기지 않게).
    private void OpenVideo(LedJson s)
    {
        string relativePath = ResolveVideoPath(s.videoFolder, s.videoFileName);
        if (relativePath == null || relativePath == openedPath) return;

        openedPath = relativePath;
        mediaPlayer.Loop = true;
        Debug.Log($"[LED] 재생 StreamingAssets/{relativePath}");
        if (!mediaPlayer.OpenMedia(MediaPathType.RelativeToStreamingAssetsFolder, relativePath, autoPlay: true))
        {
            Debug.LogError($"[LED] 영상 열기 실패: {relativePath}", this);
            openedPath = null;
        }
    }

    private string ResolveVideoPath(string folder, string fileName)
    {
        string dir = (folder ?? string.Empty).Trim().Trim('/', '\\');
        string dirFull = string.IsNullOrEmpty(dir)
            ? Application.streamingAssetsPath
            : Path.Combine(Application.streamingAssetsPath, dir);

        if (!Directory.Exists(dirFull))
        {
            Debug.LogError($"[LED] 영상 폴더가 없습니다: {dirFull}", this);
            return null;
        }

        string prefix = string.IsNullOrEmpty(dir) ? "" : dir + "/";

        if (!string.IsNullOrWhiteSpace(fileName))
            return prefix + fileName.Trim();

        string[] files = Directory.GetFiles(dirFull);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string f in files)
        {
            if (Array.IndexOf(VideoExtensions, Path.GetExtension(f).ToLowerInvariant()) >= 0)
                return prefix + Path.GetFileName(f);
        }

        Debug.LogError($"[LED] 영상 폴더에 재생할 파일이 없습니다: {dirFull}", this);
        return null;
    }

    // 플랫폼에 따라 네이티브 루프가 안 먹고 끝에서 멈추는 경우가 있어 직접 처음으로 돌린다.
    private void OnMediaPlayerEvent(MediaPlayer mp, MediaPlayerEvent.EventType eventType, ErrorCode errorCode)
    {
        switch (eventType)
        {
            case MediaPlayerEvent.EventType.FinishedPlaying:
                if (mp.Control != null)
                {
                    mp.Control.Seek(0.0);
                    mp.Control.Play();
                }
                break;

            case MediaPlayerEvent.EventType.Error:
                Debug.LogError($"[LED] AVPro 오류: {errorCode}", this);
                break;
        }
    }
}
