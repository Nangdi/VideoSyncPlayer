using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

// 영상 동기 재생 총괄. video.json 의 mode 에 따라 서버/클라이언트 역할을 맡는다.
//
// 각 PC 는 자기 video.json 의 selectedVideo(StreamingAssets/video/<폴더>) 영상을 튼다.
// 벽을 3분할한 영상처럼 PC 마다 다른 파일을 틀되, 재생 "시각"만 서버에 맞춘다.
//
// [프로토콜] 줄 단위 텍스트 (TcpClientChannel / TcpServerChannel)
//   클라이언트 → 서버 : READY               자기 영상이 열리고 첫 프레임 준비됨 (재접속/영상 변경 때마다 다시 보냄)
//   서버 → 클라이언트 : PLAY <초>           해당 시각부터 재생 시작 (최초 시작은 0, 늦게 합류하면 현재 시각)
//   서버 → 클라이언트 : SYNC <초>           서버의 현재 재생 시각. 클라이언트는 이걸 기준으로 드리프트 보정
//   클라이언트 → 서버 : LOOP_READY          영상이 끝나 첫 프레임에서 대기 중 (루프 재동기화)
//   클라이언트 → 서버 : STATUS              (진단용) 서버가 자기 재생/표시 상태를 STATUS <...> 한 줄로 답한다
//
// [흐름]
//   1) 서버/클라이언트 모두 부팅 시 자기 selectedVideo 영상을 열고 첫 프레임에서 정지.
//   2) 클라이언트는 접속 + 준비가 끝나면 READY 송신.
//   3) 서버는 자기 준비 + expectedClientCount 만큼 READY 를 받으면 PLAY 0 브로드캐스트 후 자기도 재생.
//   4) 이후 서버는 syncIntervalSeconds 마다 SYNC 를 보낸다. 재생 중 끊김을 막기 위해 보정은 하지 않고 오차만 기록한다.
//   5) 영상이 끝나면(loopResyncEnabled) 각 PC 는 첫 프레임으로 돌아가 대기하고 클라이언트는 LOOP_READY 송신.
//      서버는 자기와 READY 를 보낸 클라이언트가 모두 대기하면 PLAY 0 으로 함께 다시 시작한다.
//      - 서버: loopResyncTimeoutSeconds 안에 안 오는 클라이언트는 빼고 시작 (늦은 PC 는 PLAY 0 을 받아 바로 따라온다).
//      - 클라이언트: 서버와 끊겼거나 응답이 없으면 혼자 다시 시작 (전시 화면이 멈추지 않게).
//   6) 재생 중 클라이언트가 READY 를 보내오면(재접속·영상 변경) 그 클라이언트에게만 PLAY <현재시각>.
//   7) 설정창에서 영상을 바꾸면(SelectVideo) 그 PC 만 다시 연다.
//      - 서버가 바꾸면: 준비되는 대로 PLAY 0 을 다시 보내 전체가 처음부터 맞춰 시작.
//      - 클라이언트가 바꾸면: 준비되는 대로 READY → 서버가 현재 시각으로 합류시킴.
[DefaultExecutionOrder(100)] // Tcp*Manager 의 Start() 이후에 역할을 정하도록 늦게 실행
public class VideoSyncController : MonoBehaviour
{
    private const string MsgReady = "READY";
    private const string MsgPlay = "PLAY";
    private const string MsgSync = "SYNC";
    private const string MsgStatus = "STATUS";
    private const string MsgLoopReady = "LOOP_READY";

    // 서버의 대기 시간이 먼저 끝나도록 클라이언트는 이만큼 더 기다린 뒤에야 혼자 다시 시작한다.
    private const float ClientLoopFallbackExtraSeconds = 2f;
    private const float MinLoopResyncTimeoutSeconds = 0.5f;

    public static VideoSyncController Instance { get; private set; }

    [Header("연결")]
    [SerializeField] private SyncVideoPlayer player;
    [Tooltip("상태 표시용(선택). 비워두면 표시하지 않는다.")]
    [SerializeField] private Text statusText;

    [Header("테스트 키")]
    [SerializeField] private bool enableKeyboardTest = true;
    [Tooltip("서버: 클라이언트 수와 상관없이 모두 처음부터 재생. 클라이언트: 서버 없이 이 PC 만 처음부터 재생")]
    [SerializeField] private KeyCode restartKey = KeyCode.F5;

    public bool IsServer { get; private set; }
    public bool IsPlaybackStarted { get; private set; }
    // 이 PC 에서 재생 중인 영상 하위 폴더 이름 (예: "1").
    public string SelectedVideo => cfg != null ? cfg.selectedVideo : string.Empty;
    // 선택이 바뀌었을 때 (새 폴더 이름). 설정창 UI 갱신용.
    public event Action<string> SelectedVideoChanged;
    public bool LoopResyncEnabled => cfg != null && cfg.loopResyncEnabled;
    public float LoopResyncTimeoutSeconds => cfg != null ? cfg.loopResyncTimeoutSeconds : 0f;

    private VideoSyncJson cfg;

    // 서버 상태: READY 를 보낸 클라이언트.
    private readonly HashSet<int> readyClients = new HashSet<int>();
    private float nextSyncAt;

    // 루프 재동기화 상태 (서버/클라이언트 공통): 영상이 끝나 첫 프레임에서 다시 시작을 기다리는 중.
    private bool loopHold;
    private float loopHoldStartedAt;
    private int loopCount;
    // 서버 상태: 첫 프레임에서 대기 중이라고 알려온 클라이언트.
    private readonly HashSet<int> loopReadyClients = new HashSet<int>();
    private float lastPlayBroadcastAt;

    // 클라이언트 상태
    private bool readySent;
    private double lastDriftMs;
    private string lastAction = "-";
    private float nextDriftLogAt;

    private float nextStatusAt;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
    }

    private void Start()
    {
        cfg = JsonManager.instance != null && JsonManager.instance.videoSyncJson != null
            ? JsonManager.instance.videoSyncJson
            : new VideoSyncJson();
        IsServer = cfg.IsServer;

        if (player == null)
            player = FindObjectOfType<SyncVideoPlayer>();
        if (player == null)
        {
            Debug.LogError("[Sync] SyncVideoPlayer 를 찾을 수 없습니다.", this);
            enabled = false;
            return;
        }

        player.Configure(cfg);
        player.Ready += OnPlayerReady;
        player.Error += OnPlayerError;
        player.ReachedStartAfterEnd += OnPlayerReachedStartAfterEnd;

        if (IsServer)
            SetupServer();
        else
            SetupClient();

        Debug.Log($"[Sync] 역할={(IsServer ? "SERVER" : "CLIENT")} video={cfg.videoFolder}/{cfg.selectedVideo} " +
                  $"file={(string.IsNullOrEmpty(cfg.videoFileName) ? "(auto)" : cfg.videoFileName)} " +
                  $"clients={cfg.expectedClientCount} loopResync={cfg.loopResyncEnabled} correction={CorrectionActive}");

        LoadVideo(cfg.selectedVideo);
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;

        if (player != null)
        {
            player.Ready -= OnPlayerReady;
            player.Error -= OnPlayerError;
            player.ReachedStartAfterEnd -= OnPlayerReachedStartAfterEnd;
        }

        if (TcpServerManager.Instance != null)
        {
            TcpServerManager.Instance.MessageReceived -= OnServerMessage;
            TcpServerManager.Instance.ClientConnectionChanged -= OnServerClientChanged;
        }

        if (TcpClientManager.Instance != null)
        {
            TcpClientManager.Instance.MessageReceived -= OnClientMessage;
            TcpClientManager.Instance.ConnectionChanged -= OnClientConnectionChanged;
        }
    }

    private void Update()
    {
        if (IsServer)
            UpdateServer();

        if (loopHold)
        {
            if (IsServer) UpdateServerLoopHold();
            else UpdateClientLoopHold();
        }

        if (enableKeyboardTest && Input.GetKeyDown(restartKey))
        {
            if (IsServer)
                RestartAll();
            else
                PlayLocally();
        }

        if (statusText != null && Time.unscaledTime >= nextStatusAt)
        {
            nextStatusAt = Time.unscaledTime + 0.25f;
            statusText.text = BuildStatusText();
        }
    }

    // StreamingAssets/video 아래의 선택 가능한 하위 폴더 목록.
    public List<string> GetAvailableVideos()
    {
        return SyncVideoPlayer.ListSubFolders(cfg != null ? cfg.videoFolder : "video");
    }

    // 이 PC 가 재생할 영상(하위 폴더)을 바꾼다. 다른 PC 에는 영향 없이 이 PC 만 다시 연다.
    public void SelectVideo(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) || folderName == cfg.selectedVideo)
            return;

        Debug.Log($"[Sync] 영상 변경 {cfg.selectedVideo} → {folderName}");
        cfg.selectedVideo = folderName.Trim();
        JsonManager.instance?.SaveVideoSyncData();

        // 준비가 끝나면 OnPlayerReady 에서 서버는 PLAY 0 재전송, 클라이언트는 READY 재전송으로 이어진다.
        IsPlaybackStarted = false;
        readySent = false;
        ClearLoopHold();
        player.Pause();
        LoadVideo(cfg.selectedVideo);
        SelectedVideoChanged?.Invoke(cfg.selectedVideo);
    }

    // 루프 재동기화 사용 여부를 바꾸고 저장한다. 첫 프레임에서 대기 중이었다면 바로 다시 재생한다.
    public void SetLoopResyncEnabled(bool enabled)
    {
        if (cfg == null || cfg.loopResyncEnabled == enabled)
            return;

        cfg.loopResyncEnabled = enabled;
        JsonManager.instance?.SaveVideoSyncData();
        player.SetHoldAtEnd(enabled);
        Debug.Log($"[Sync] 루프 재동기화 {(enabled ? "사용" : "사용 안 함")} (correction={CorrectionActive})");

        if (!enabled && loopHold)
        {
            if (IsServer) RestartServerAfterLoop("설정 변경");
            else RestartClientAfterLoop("설정 변경");
        }
    }

    public void SetLoopResyncTimeout(float seconds)
    {
        if (cfg == null)
            return;

        cfg.loopResyncTimeoutSeconds = Mathf.Max(MinLoopResyncTimeoutSeconds, seconds);
        JsonManager.instance?.SaveVideoSyncData();
        Debug.Log($"[Sync] 루프 재동기화 대기 시간 {cfg.loopResyncTimeoutSeconds:F1}초");
    }

    private void LoadVideo(string folderName)
    {
        string folder = cfg.videoFolder.Trim().Trim('/', '\\') + "/" + folderName;
        player.Load(folder, cfg.videoFileName, cfg.audioEnabled);
    }

    // ---------------------------------------------------------------- 서버

    private void SetupServer()
    {
        // 서버 PC 에서는 클라이언트 채널이 필요 없다 (autoStart 로 켜졌으면 끈다).
        if (TcpClientManager.Instance != null)
            TcpClientManager.Instance.StopChannel();

        var server = TcpServerManager.Instance;
        if (server == null)
        {
            Debug.LogError("[Sync] 서버 모드인데 TcpServerManager 가 씬에 없습니다.", this);
            return;
        }

        server.MessageReceived += OnServerMessage;
        server.ClientConnectionChanged += OnServerClientChanged;
        server.StartServer();
    }

    private void UpdateServer()
    {
        if (IsPlaybackStarted && player.IsPlaying && Time.unscaledTime >= nextSyncAt)
        {
            nextSyncAt = Time.unscaledTime + Mathf.Max(0.1f, cfg.syncIntervalSeconds);
            TcpServerManager.Instance?.Broadcast(FormatTimeMessage(MsgSync, player.CurrentTime));
        }
    }

    // 서버 자신이 첫 프레임에서 대기 중일 때: 모두 모이거나 대기 시간이 지나면 함께 다시 시작한다.
    private void UpdateServerLoopHold()
    {
        if (readyClients.IsSubsetOf(loopReadyClients))
        {
            RestartServerAfterLoop("전원 준비");
            return;
        }

        if (Time.unscaledTime - loopHoldStartedAt >= Mathf.Max(MinLoopResyncTimeoutSeconds, cfg.loopResyncTimeoutSeconds))
        {
            var missing = new List<int>(readyClients);
            missing.RemoveAll(loopReadyClients.Contains);
            Debug.LogWarning($"[Sync] 루프 재동기화 대기 시간 초과. 미응답 클라이언트: #{string.Join(", #", missing)}");
            RestartServerAfterLoop("시간 초과");
        }
    }

    private void RestartServerAfterLoop(string reason)
    {
        loopCount++;
        Debug.Log($"[Sync] 루프 #{loopCount} 다시 시작 ({reason}) 대기={(Time.unscaledTime - loopHoldStartedAt) * 1000f:F0}ms " +
                  $"준비={loopReadyClients.Count}/{readyClients.Count}");
        ClearLoopHold();
        lastPlayBroadcastAt = Time.unscaledTime;
        TcpServerManager.Instance?.Broadcast(FormatTimeMessage(MsgPlay, 0.0));
        player.PlayFrom(0.0);
        nextSyncAt = Time.unscaledTime + Mathf.Max(0.1f, cfg.syncIntervalSeconds);
    }

    private void OnServerMessage(int clientId, string line)
    {
        string cmd = ParseCommand(line, out string arg);

        if (cmd == MsgLoopReady)
        {
            // 서버가 PLAY 0 을 보낸 직후 엇갈려 도착한 LOOP_READY 는 다음 바퀴에 남기면 안 된다 (그 클라이언트는 곧 PLAY 0 을 받는다).
            // 재생 위치로 판단하면 안 된다: 서버가 첫 프레임으로 돌아가는 중에도 위치가 0 근처라,
            // 거의 동시에 끝난 클라이언트의 정상 신호까지 버리게 된다. 그래서 마지막 시작 이후 지난 시간으로 판단한다.
            float sinceStart = Time.unscaledTime - lastPlayBroadcastAt;
            if (cfg.loopResyncEnabled && sinceStart >= player.Duration * 0.5)
            {
                loopReadyClients.Add(clientId);
                Debug.Log($"[Sync] #{clientId} LOOP_READY ({loopReadyClients.Count}/{readyClients.Count})");
            }
            else
            {
                Debug.Log($"[Sync] #{clientId} LOOP_READY 무시 (loopResync={cfg.loopResyncEnabled} 시작 후 {sinceStart:F3}s)");
            }
            return;
        }

        if (cmd == MsgReady)
        {
            readyClients.Add(clientId);
            Debug.Log($"[Sync] #{clientId} READY ({readyClients.Count}/{cfg.expectedClientCount})");

            if (loopHold)
            {
                // 다시 시작을 기다리는 중이면 곧 나갈 PLAY 0 으로 함께 시작한다.
                loopReadyClients.Add(clientId);
            }
            else if (IsPlaybackStarted)
            {
                // 재생 중 합류(재접속·영상 변경) → 그 클라이언트만 현재 시각부터 따라오게 한다.
                TcpServerManager.Instance?.SendTo(clientId, FormatTimeMessage(MsgPlay, player.CurrentTime));
            }
            else
            {
                TryStartPlayback();
            }
            return;
        }

        if (cmd == MsgStatus)
        {
            TcpServerManager.Instance?.SendTo(clientId, MsgStatus + " " + player.GetDisplayDiagnostics());
            return;
        }

        Debug.LogWarning($"[Sync] 알 수 없는 메시지 #{clientId}: {line}");
    }

    private void OnServerClientChanged(int clientId, bool connected)
    {
        if (!connected)
        {
            readyClients.Remove(clientId);
            loopReadyClients.Remove(clientId);
        }
    }

    // 서버 자신과 필요한 수의 클라이언트가 모두 준비되면 동시에 재생을 시작한다.
    private void TryStartPlayback()
    {
        if (IsPlaybackStarted) return;
        if (!player.IsReady) return;
        if (readyClients.Count < cfg.expectedClientCount) return;

        Debug.Log("[Sync] 모두 준비됨 → 재생 시작");
        IsPlaybackStarted = true;
        ClearLoopHold();
        lastPlayBroadcastAt = Time.unscaledTime;
        TcpServerManager.Instance?.Broadcast(FormatTimeMessage(MsgPlay, 0.0));
        player.PlayFrom(0.0);
        nextSyncAt = Time.unscaledTime + Mathf.Max(0.1f, cfg.syncIntervalSeconds);
        StartCoroutine(LogDisplayDiagnosticsLater());
    }

    // 접속 중인 모두를 처음부터 다시 재생시킨다 (테스트/운영 편의).
    public void RestartAll()
    {
        if (!IsServer) return;
        if (!player.IsReady)
        {
            Debug.LogWarning("[Sync] 영상이 아직 준비되지 않아 재생할 수 없습니다.");
            return;
        }

        Debug.Log("[Sync] 처음부터 다시 재생");
        IsPlaybackStarted = true;
        ClearLoopHold();
        lastPlayBroadcastAt = Time.unscaledTime;
        TcpServerManager.Instance?.Broadcast(FormatTimeMessage(MsgPlay, 0.0));
        player.PlayFrom(0.0);
        nextSyncAt = Time.unscaledTime + Mathf.Max(0.1f, cfg.syncIntervalSeconds);
        StartCoroutine(LogDisplayDiagnosticsLater());
    }

    // 재생 시작 잠시 뒤 화면 표시 상태를 한 번 기록한다 (재생은 되는데 화면이 검을 때 원인 확인용).
    private System.Collections.IEnumerator LogDisplayDiagnosticsLater()
    {
        yield return new WaitForSecondsRealtime(2f);
        Debug.Log("[Sync] 표시 상태: " + player.GetDisplayDiagnostics());
    }

    // 서버 없이 이 PC 만 처음부터 재생한다 (클라이언트 단독 테스트용). 이후 서버가 붙으면 PLAY/SYNC 를 그대로 따른다.
    public void PlayLocally()
    {
        if (!player.IsReady)
        {
            Debug.LogWarning("[Sync] 영상이 아직 준비되지 않아 재생할 수 없습니다.");
            return;
        }

        Debug.Log("[Sync] 로컬 재생 (테스트)");
        IsPlaybackStarted = true;
        ClearLoopHold();
        player.PlayFrom(0.0);
        StartCoroutine(LogDisplayDiagnosticsLater());
    }

    // ---------------------------------------------------------------- 클라이언트

    private void SetupClient()
    {
        if (TcpServerManager.Instance != null)
            TcpServerManager.Instance.StopServer();

        var client = TcpClientManager.Instance;
        if (client == null)
        {
            Debug.LogError("[Sync] 클라이언트 모드인데 TcpClientManager 가 씬에 없습니다.", this);
            return;
        }

        client.MessageReceived += OnClientMessage;
        client.ConnectionChanged += OnClientConnectionChanged;
        client.StartChannel();
    }

    private void OnClientConnectionChanged(bool connected)
    {
        readySent = false;
        if (connected)
            TrySendReady();
    }

    private void OnClientMessage(string line)
    {
        string cmd = ParseCommand(line, out string arg);

        switch (cmd)
        {
            case MsgPlay:
                if (TryParseSeconds(arg, out double startAt))
                {
                    if (loopHold)
                    {
                        loopCount++;
                        Debug.Log($"[Sync] 루프 #{loopCount} 다시 시작 (서버 신호) 대기={(Time.unscaledTime - loopHoldStartedAt) * 1000f:F0}ms");
                    }
                    else
                    {
                        StartCoroutine(LogDisplayDiagnosticsLater());
                    }

                    ClearLoopHold();
                    IsPlaybackStarted = true;
                    player.PlayFrom(startAt);
                }
                break;

            case MsgSync:
                if (TryParseSeconds(arg, out double serverTime))
                    HandleSync(serverTime);
                break;

            default:
                Debug.LogWarning($"[Sync] 알 수 없는 메시지: {line}");
                break;
        }
    }

    private void HandleSync(double serverTime)
    {
        if (!player.IsPlaying)
            return;

        lastDriftMs = player.ApplyServerTime(serverTime, CorrectionActive, out lastAction);

        if (cfg.driftLogIntervalSeconds > 0f && Time.unscaledTime >= nextDriftLogAt)
        {
            nextDriftLogAt = Time.unscaledTime + cfg.driftLogIntervalSeconds;
            Debug.Log($"[Sync] drift={lastDriftMs:+0.0;-0.0}ms action={lastAction} rate={player.CurrentRate:F2} " +
                      $"server={serverTime:F3}s local={player.CurrentTime:F3}s");
        }
    }

    // 클라이언트가 첫 프레임에서 대기 중일 때: 서버와 끊겼거나 응답이 없으면 혼자 다시 시작한다.
    private void UpdateClientLoopHold()
    {
        var client = TcpClientManager.Instance;
        if (client == null || !client.IsConnected)
        {
            RestartClientAfterLoop("서버 연결 없음");
            return;
        }

        float limit = Mathf.Max(MinLoopResyncTimeoutSeconds, cfg.loopResyncTimeoutSeconds) + ClientLoopFallbackExtraSeconds;
        if (Time.unscaledTime - loopHoldStartedAt >= limit)
            RestartClientAfterLoop("서버 응답 없음");
    }

    private void RestartClientAfterLoop(string reason)
    {
        loopCount++;
        Debug.LogWarning($"[Sync] 루프 #{loopCount} 혼자 다시 시작 ({reason})");
        ClearLoopHold();
        player.PlayFrom(0.0);
    }

    // 접속돼 있고 영상도 준비됐을 때 한 번만 READY 를 보낸다.
    private void TrySendReady()
    {
        if (readySent) return;
        var client = TcpClientManager.Instance;
        if (client == null || !client.IsConnected || !player.IsReady) return;

        if (client.Send(MsgReady))
            readySent = true;
    }

    // ---------------------------------------------------------------- 공통

    private void OnPlayerReady()
    {
        if (IsServer)
            TryStartPlayback();
        else
            TrySendReady();
    }

    // 영상이 끝나 첫 프레임으로 돌아왔다. 판단은 Update 의 UpdateServer/ClientLoopHold 에서 한다.
    private void OnPlayerReachedStartAfterEnd()
    {
        loopHold = true;
        loopHoldStartedAt = Time.unscaledTime;

        if (!IsServer && TcpClientManager.Instance != null && TcpClientManager.Instance.IsConnected)
            TcpClientManager.Instance.Send(MsgLoopReady);
    }

    private void ClearLoopHold()
    {
        loopHold = false;
        loopReadyClients.Clear();
    }

    // 루프 재동기화를 쓰면 재생 중 보정(Seek·속도 조절)은 하지 않는다. 그 동작이 끊김의 원인이 되기 때문이다.
    private bool CorrectionActive => cfg.driftCorrectionEnabled && !cfg.loopResyncEnabled;

    private void OnPlayerError(string message)
    {
        Debug.LogError($"[Sync] 영상 오류: {message}", this);
    }

    private static string FormatTimeMessage(string cmd, double seconds)
    {
        return cmd + " " + seconds.ToString("F3", CultureInfo.InvariantCulture);
    }

    // "PLAY 12.345" → ("PLAY", "12.345")
    private static string ParseCommand(string line, out string arg)
    {
        arg = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
            return string.Empty;

        string trimmed = line.Trim();
        int space = trimmed.IndexOf(' ');
        if (space < 0)
            return trimmed.ToUpperInvariant();

        arg = trimmed.Substring(space + 1).Trim();
        return trimmed.Substring(0, space).ToUpperInvariant();
    }

    private static bool TryParseSeconds(string arg, out double seconds)
    {
        return double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
    }

    private string BuildStatusText()
    {
        string role = IsServer ? "SERVER" : "CLIENT";
        string net;
        if (IsServer)
        {
            var s = TcpServerManager.Instance;
            net = s != null && s.IsListening
                ? $"listen:{JsonManager.instance?.tcpJson.port}  clients:{s.ConnectedClientCount}  ready:{readyClients.Count}/{cfg.expectedClientCount}"
                : "server off";
        }
        else
        {
            var c = TcpClientManager.Instance;
            net = c != null && c.IsConnected
                ? $"connected {JsonManager.instance?.tcpJson.host}:{JsonManager.instance?.tcpJson.port}  ready:{(readySent ? "sent" : "-")}"
                : "disconnected";
        }

        string video = player.IsReady
            ? $"{player.CurrentTime:F2}/{player.Duration:F2}s  {(loopHold ? "loop-hold" : player.IsPlaying ? "playing" : "paused")}  rate:{player.CurrentRate:F2}  loop:{loopCount}"
            : "loading...";

        string drift = IsServer ? string.Empty : $"\ndrift:{lastDriftMs:+0.0;-0.0}ms  action:{lastAction}";

        return $"[{role}] {net}\nvideo:{cfg.selectedVideo}  {video}{drift}";
    }
}
