using System;
using System.Collections.Generic;
using System.IO;
using RenderHeads.Media.AVProVideo;
using UnityEngine;

// AVPro MediaPlayer 를 동기 재생 용도로 감싼 래퍼.
// - 파일을 미리 열어 첫 프레임에서 정지시킨 뒤 Ready 이벤트로 알린다.
// - 서버가 알려준 시각(기준 시각)에 맞춰 재생 속도 조절/Seek 으로 드리프트를 보정한다.
// 화면 출력(DisplayUGUI, ApplyToMesh 등)은 씬에서 MediaPlayer 에 따로 붙인다.
public class SyncVideoPlayer : MonoBehaviour
{
    // 루프 경계 근처에서는 Seek 보정을 하지 않는다 (경계를 넘나드는 오판 방지).
    private const double LoopBoundaryGuardSeconds = 0.5;
    // Seek 직후에는 디코더가 안정될 때까지 보정을 쉰다.
    private const float SeekSettleSeconds = 1f;

    [SerializeField] private MediaPlayer mediaPlayer;

    // 파일이 열리고 첫 프레임이 준비됐을 때 (한 번만).
    public event Action Ready;
    // 열기/재생 중 오류.
    public event Action<string> Error;

    public bool IsReady { get; private set; }
    public string LoadedFileName { get; private set; }
    // 마지막으로 Load 에 넘긴 폴더 (StreamingAssets 기준). 같은 폴더면 다시 열지 않기 위한 비교용.
    public string LoadedFolder { get; private set; }
    public float CurrentRate { get; private set; } = 1f;
    public MediaPlayer MediaPlayer => mediaPlayer;

    private IMediaControl Control => mediaPlayer != null ? mediaPlayer.Control : null;
    private IMediaInfo Info => mediaPlayer != null ? mediaPlayer.Info : null;

    public bool IsPlaying => Control != null && Control.IsPlaying();
    public bool IsSeeking => Control != null && Control.IsSeeking();
    public double CurrentTime => Control != null ? Control.GetCurrentTime() : 0.0;
    public double Duration => Info != null ? Info.GetDuration() : 0.0;

    // 드리프트 보정 파라미터 (VideoSyncJson 에서 가져옴)
    private float rateAdjustThresholdMs = 40f;
    private float seekThresholdMs = 150f;
    private float rateAdjustAmount = 0.03f;
    private float lastSeekAt = -100f;
    // Seek 는 요청한 시각보다 늦게 자리를 잡으므로(디코더 지연) 그만큼 앞선 시각을 요청한다.
    // 값은 Seek 후 실제 오차를 보고 자동으로 학습한다.
    private double seekLeadSeconds;
    private bool learnSeekLead;
    private const double MaxSeekLeadSeconds = 1.0;

    // 끝에서 멈춰 첫 프레임으로 돌아가는 동작(루프 재동기화용)의 진행 상태.
    private enum EndState { None, Watching, Rewinding, AtStart }

    // 재생 직후에는 이전 재생의 "끝남" 상태가 남아 있을 수 있어 잠시 종료 판정을 하지 않는다.
    private const float FinishGuardSeconds = 1f;
    // Seek 직후에는 IsSeeking 이 아직 false 일 수 있어 최소한 이만큼은 기다린다.
    private const float RewindMinSeconds = 0.2f;
    // Seek 완료 신호가 오지 않아도 이 시간이 지나면 준비된 것으로 보고 넘어간다 (전시가 멈추지 않게).
    private const float RewindMaxSeconds = 3f;
    // 끝 근처에서 시각이 이 시간 이상 멈춰 있으면 IsFinished 가 false 여도 끝난 것으로 본다.
    private const double StallNearEndSeconds = 1.0;
    private const float StallTimeoutSeconds = 1f;

    private bool holdAtEnd;
    private EndState endState = EndState.None;
    private float playStartedAt;
    private float rewindStartedAt;
    private double lastObservedTime = -1.0;
    private float lastTimeAdvanceAt;

    // holdAtEnd 일 때, 영상이 끝나 첫 프레임으로 돌아가 재생 준비를 마쳤을 때.
    public event Action ReachedStartAfterEnd;

    private void Awake()
    {
        if (mediaPlayer == null)
            mediaPlayer = GetComponent<MediaPlayer>();
        if (mediaPlayer == null)
            mediaPlayer = FindObjectOfType<MediaPlayer>();

        if (mediaPlayer == null)
        {
            Debug.LogError("[Video] MediaPlayer 를 찾을 수 없습니다. 인스펙터에서 연결하세요.", this);
            return;
        }

        // 열기/재생 타이밍은 이 클래스가 제어한다.
        mediaPlayer.AutoOpen = false;
        mediaPlayer.AutoStart = false;
        mediaPlayer.Events.AddListener(OnMediaPlayerEvent);

        // 영상이 없거나 바뀌는 동안 AVPro 아이콘/흰 화면 대신 검정을 보여준다.
        foreach (var display in FindObjectsOfType<DisplayUGUI>(true))
        {
            if (display.Player != mediaPlayer) continue;
            display.NoDefaultDisplay = false;
            display.DisplayInEditor = false;
            display.DefaultTexture = Texture2D.blackTexture;
        }
    }

    private void OnDestroy()
    {
        if (mediaPlayer != null)
            mediaPlayer.Events.RemoveListener(OnMediaPlayerEvent);
    }

    public void Configure(VideoSyncJson cfg)
    {
        if (cfg == null) return;
        rateAdjustThresholdMs = Mathf.Max(0f, cfg.rateAdjustThresholdMs);
        seekThresholdMs = Mathf.Max(rateAdjustThresholdMs, cfg.seekThresholdMs);
        rateAdjustAmount = Mathf.Clamp(cfg.rateAdjustAmount, 0f, 0.5f);
        SetHoldAtEnd(cfg.loopResyncEnabled);
    }

    // true 면 자체 루프를 끄고, 영상이 끝나면 첫 프레임으로 돌아가 PlayFrom(0) 을 기다린다.
    // false 면 플레이어가 각자 루프 재생한다.
    public void SetHoldAtEnd(bool hold)
    {
        holdAtEnd = hold;
        if (mediaPlayer != null)
            mediaPlayer.Loop = !hold;
        endState = hold && IsPlaying ? EndState.Watching : EndState.None;
    }

    private void Update()
    {
        if (!holdAtEnd || Control == null || !IsReady)
            return;

        if (endState == EndState.Watching)
        {
            if (HasReachedEnd())
                BeginRewind();
        }
        else if (endState == EndState.Rewinding)
        {
            float elapsed = Time.unscaledTime - rewindStartedAt;
            if (elapsed >= RewindMinSeconds && (!IsSeeking || elapsed >= RewindMaxSeconds))
            {
                endState = EndState.AtStart;
                Debug.Log($"[Video] 첫 프레임 준비 완료 ({elapsed * 1000f:F0}ms, seeking={IsSeeking})");
                ReachedStartAfterEnd?.Invoke();
            }
        }
    }

    private bool HasReachedEnd()
    {
        float now = Time.unscaledTime;
        double time = CurrentTime;
        if (Math.Abs(time - lastObservedTime) > 0.0001)
        {
            lastObservedTime = time;
            lastTimeAdvanceAt = now;
        }

        if (now - playStartedAt < FinishGuardSeconds)
            return false;
        if (Control.IsFinished())
            return true;

        // 종료 신호를 놓쳐 마지막 프레임에 영원히 멈춰 있는 일을 막는다.
        double duration = Duration;
        return duration > 0.0 && duration - time < StallNearEndSeconds && now - lastTimeAdvanceAt > StallTimeoutSeconds;
    }

    private void BeginRewind()
    {
        Debug.Log($"[Video] 영상 끝 (time={CurrentTime:F3}s) → 첫 프레임으로 이동");
        SetRate(1f);
        Control.Pause();
        Control.Seek(0.0);
        lastSeekAt = Time.unscaledTime;
        rewindStartedAt = Time.unscaledTime;
        endState = EndState.Rewinding;
    }

    // AVPro 가 열 수 있는 대표 확장자. 폴더에서 자동 선택할 때만 쓴다.
    private static readonly string[] VideoExtensions = { ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v" };

    // StreamingAssets/<folder>/<fileName> 영상을 열고 첫 프레임에서 대기한다.
    // fileName 이 비어 있으면 폴더 안의 첫 번째 영상 파일(이름순)을 사용한다.
    public bool Load(string folder, string fileName, bool audioEnabled)
    {
        if (mediaPlayer == null)
            return false;

        string relativePath = ResolveVideoPath(folder, fileName, out string error);
        if (relativePath == null)
        {
            Debug.LogError($"[Video] {error}", this);
            Error?.Invoke(error);
            return false;
        }

        IsReady = false;
        LoadedFileName = relativePath;
        LoadedFolder = folder;
        CurrentRate = 1f;
        endState = EndState.None;

        mediaPlayer.Loop = !holdAtEnd;
        mediaPlayer.AudioMuted = !audioEnabled;

        Debug.Log($"[Video] 열기 StreamingAssets/{relativePath} (audio={(audioEnabled ? "on" : "mute")})");
        if (!mediaPlayer.OpenMedia(MediaPathType.RelativeToStreamingAssetsFolder, relativePath, autoPlay: false))
        {
            string msg = $"영상 열기 실패: {relativePath}";
            Debug.LogError($"[Video] {msg}", this);
            Error?.Invoke(msg);
            return false;
        }
        return true;
    }

    // StreamingAssets/<root> 아래의 하위 폴더 이름 목록 (이름순, 숫자는 숫자 크기순).
    public static List<string> ListSubFolders(string root)
    {
        var result = new List<string>();
        string rootFull = Path.Combine(Application.streamingAssetsPath, (root ?? string.Empty).Trim().Trim('/', '\\'));
        if (!Directory.Exists(rootFull))
            return result;

        foreach (string dir in Directory.GetDirectories(rootFull))
        {
            string name = Path.GetFileName(dir);
            if (!name.StartsWith("."))
                result.Add(name);
        }

        // "1","2","10" 처럼 숫자 폴더는 숫자 순서로, 나머지는 이름순으로.
        result.Sort((a, b) =>
        {
            bool na = int.TryParse(a, out int ia);
            bool nb = int.TryParse(b, out int ib);
            if (na && nb) return ia.CompareTo(ib);
            if (na) return -1;
            if (nb) return 1;
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }

    // StreamingAssets 기준 상대 경로를 돌려준다. 못 찾으면 null 과 함께 이유를 error 로 알려준다.
    private static string ResolveVideoPath(string folder, string fileName, out string error)
    {
        error = null;
        folder = (folder ?? string.Empty).Trim().Trim('/', '\\');
        string folderFull = string.IsNullOrEmpty(folder)
            ? Application.streamingAssetsPath
            : Path.Combine(Application.streamingAssetsPath, folder);

        if (!Directory.Exists(folderFull))
        {
            error = $"영상 폴더가 없습니다: {folderFull}";
            return null;
        }

        // 파일명이 지정돼 있으면 그 파일을 그대로 쓴다.
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string full = Path.Combine(folderFull, fileName.Trim());
            if (!File.Exists(full))
            {
                error = $"영상 파일이 없습니다: {full}";
                return null;
            }
            return string.IsNullOrEmpty(folder) ? fileName.Trim() : folder + "/" + fileName.Trim();
        }

        // 비어 있으면 폴더 안의 영상 파일 중 이름순 첫 번째.
        string[] files = Directory.GetFiles(folderFull);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string f in files)
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (Array.IndexOf(VideoExtensions, ext) < 0)
                continue;

            string name = Path.GetFileName(f);
            if (files.Length > 1)
                Debug.Log($"[Video] 폴더에서 자동 선택: {name}");
            return string.IsNullOrEmpty(folder) ? name : folder + "/" + name;
        }

        error = $"영상 폴더에 재생할 파일이 없습니다 ({string.Join(", ", VideoExtensions)}): {folderFull}";
        return null;
    }

    // 지정 시각(초)부터 재생. 0 이면 처음부터.
    public void PlayFrom(double timeSeconds)
    {
        if (Control == null || !IsReady)
            return;

        SetRate(1f);

        double target = ClampToDuration(timeSeconds);
        // 루프 재동기화로 이미 첫 프레임에 와 있으면(또는 가는 중이면) Seek 를 다시 걸지 않는다.
        bool alreadyAtStart = endState == EndState.Rewinding || endState == EndState.AtStart;
        endState = EndState.Watching;
        playStartedAt = Time.unscaledTime;
        lastObservedTime = -1.0;

        if (target <= 0.0)
        {
            // 처음부터: 모두가 같은 조건(정지 상태)에서 출발하므로 선행량 없이 0 으로.
            if (!alreadyAtStart && Math.Abs(CurrentTime) > 0.001)
            {
                Control.Seek(0.0);
                lastSeekAt = Time.unscaledTime;
            }
        }
        else
        {
            // 늦게 합류: 이미 재생 중인 서버를 따라잡아야 하므로 선행량을 더한다.
            SeekWithLead(target);
        }

        Control.Play();
        Debug.Log($"[Video] 재생 시작 from={target:F3}s");
    }

    public void Pause()
    {
        if (Control == null) return;
        endState = EndState.None;
        Control.Pause();
        SetRate(1f);
    }

    public void SetRate(float rate)
    {
        if (Control == null) return;
        if (Mathf.Approximately(CurrentRate, rate)) return;

        CurrentRate = rate;
        Control.SetPlaybackRate(rate);
    }

    // 서버의 현재 재생 시각을 기준으로 내 재생 위치를 보정한다.
    // 반환값은 보정 전 오차(ms, 양수 = 내가 앞서감). 보정 여부와 무관하게 오차는 항상 계산한다.
    // correct=false 면 측정만 하고 손대지 않는다.
    public double ApplyServerTime(double serverTimeSeconds, bool correct, out string action)
    {
        action = "none";
        if (Control == null || !IsReady || !IsPlaying)
            return 0.0;

        double duration = Duration;
        double diff = CurrentTime - serverTimeSeconds;

        // 루프 재생이므로 경계를 넘어간 경우 짧은 쪽으로 해석한다.
        if (duration > 0.0)
        {
            if (diff > duration * 0.5) diff -= duration;
            else if (diff < -duration * 0.5) diff += duration;
        }

        double driftMs = diff * 1000.0;
        if (!correct)
            return driftMs;

        // Seek 직후 안정화 대기 / Seek 진행 중이면 이번 턴은 건너뛴다.
        if (IsSeeking || Time.unscaledTime - lastSeekAt < SeekSettleSeconds)
        {
            action = "settling";
            return driftMs;
        }

        // 직전 Seek 의 결과 오차만큼 다음 Seek 의 선행량을 조정한다 (뒤처졌으면 더 앞을 요청).
        if (learnSeekLead)
        {
            learnSeekLead = false;
            seekLeadSeconds = Math.Max(0.0, Math.Min(MaxSeekLeadSeconds, seekLeadSeconds - diff));
            Debug.Log($"[Video] seek lead 갱신 → {seekLeadSeconds * 1000.0:F0}ms (직전 오차 {driftMs:+0.0;-0.0}ms)");
        }

        double absMs = Math.Abs(driftMs);

        if (absMs >= seekThresholdMs)
        {
            bool nearBoundary = duration > 0.0 &&
                (serverTimeSeconds < LoopBoundaryGuardSeconds || serverTimeSeconds > duration - LoopBoundaryGuardSeconds);
            if (nearBoundary)
            {
                action = "skip(boundary)";
                return driftMs;
            }

            SetRate(1f);
            SeekWithLead(serverTimeSeconds);
            action = "seek";
            return driftMs;
        }

        if (absMs >= rateAdjustThresholdMs)
        {
            // 앞서가면 느리게, 뒤처지면 빠르게.
            float rate = driftMs > 0 ? 1f - rateAdjustAmount : 1f + rateAdjustAmount;
            SetRate(rate);
            action = rate < 1f ? "slow" : "fast";
            return driftMs;
        }

        // 임계값의 1/4 안으로 들어오면 정상 속도로 복귀 (히스테리시스).
        if (!Mathf.Approximately(CurrentRate, 1f) && absMs <= rateAdjustThresholdMs * 0.25f)
        {
            SetRate(1f);
            action = "rate=1";
        }

        return driftMs;
    }

    // 화면 표시 진단 문자열 (텍스처/캔버스/재질 상태). 재생은 되는데 화면에 안 나올 때 원인을 좁히는 용도.
    public string GetDisplayDiagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"ready={IsReady} playing={IsPlaying} time={CurrentTime:F2} dur={Duration:F2} rate={CurrentRate:F2}");
        if (mediaPlayer != null)
        {
            var tp = mediaPlayer.TextureProducer;
            Texture tex = tp != null ? tp.GetTexture() : null;
            sb.Append($" | producer={(tp != null)} tex={(tex != null ? $"{tex.width}x{tex.height}" : "null")}");
            sb.Append($" muted={mediaPlayer.AudioMuted} vol={mediaPlayer.AudioVolume:F2}");
        }

        var displays = FindObjectsOfType<DisplayUGUI>(true);
        sb.Append($" | displays={displays.Length}");
        foreach (var d in displays)
        {
            var canvas = d.canvas;
            var rt = d.rectTransform;
            sb.Append($" [{d.name}: mine={(d.Player == mediaPlayer)} active={d.isActiveAndEnabled} valid={d.HasValidTexture()}");
            sb.Append($" main={(d.mainTexture != null ? d.mainTexture.name + " " + d.mainTexture.width + "x" + d.mainTexture.height : "null")}");
            sb.Append($" rect={rt.rect.width:F0}x{rt.rect.height:F0} scale={rt.lossyScale.x:F2}");
            sb.Append($" mat={(d.material != null ? d.material.shader.name : "null")} color={d.color}");
            sb.Append($" canvas={(canvas != null ? $"{canvas.renderMode}/order{canvas.sortingOrder}/sf{canvas.scaleFactor:F2}/en{canvas.enabled}" : "null")}");
            sb.Append($" cull={d.canvasRenderer.cull} alpha={d.canvasRenderer.GetAlpha():F2}]");
        }
        return sb.ToString();
    }

    // 학습된 선행량을 더해 Seek 하고, 안정화 후 오차를 보고 선행량을 다시 학습하도록 표시한다.
    private void SeekWithLead(double timeSeconds)
    {
        double target = ClampToDuration(timeSeconds + seekLeadSeconds);
        Control.Seek(target);
        lastSeekAt = Time.unscaledTime;
        learnSeekLead = true;
    }

    private double ClampToDuration(double t)
    {
        double duration = Duration;
        if (t < 0.0) return 0.0;
        if (duration > 0.0 && t >= duration) return Math.Max(0.0, duration - 0.001);
        return t;
    }

    private void OnMediaPlayerEvent(MediaPlayer mp, MediaPlayerEvent.EventType eventType, ErrorCode errorCode)
    {
        switch (eventType)
        {
            // 플랫폼에 따라 FirstFrameReady 가 재생 전엔 오지 않을 수 있어 둘 중 먼저 오는 쪽을 준비 완료로 본다.
            case MediaPlayerEvent.EventType.ReadyToPlay:
            case MediaPlayerEvent.EventType.FirstFrameReady:
                if (!IsReady)
                {
                    IsReady = true;
                    Debug.Log($"[Video] 준비 완료 ({eventType}) duration={Duration:F3}s");
                    Ready?.Invoke();
                }
                break;

            case MediaPlayerEvent.EventType.Error:
                {
                    string msg = $"AVPro 오류: {errorCode}";
                    Debug.LogError($"[Video] {msg}", this);
                    Error?.Invoke(msg);
                }
                break;

            case MediaPlayerEvent.EventType.Closing:
                IsReady = false;
                break;
        }
    }
}
