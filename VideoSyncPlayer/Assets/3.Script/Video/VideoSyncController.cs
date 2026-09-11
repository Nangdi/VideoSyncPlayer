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
//   클라이언트 → 서버 : STATUS              (진단용) 서버가 자기 재생/표시 상태를 STATUS <...> 한 줄로 답한다
//
// [흐름]
//   1) 서버/클라이언트 모두 부팅 시 자기 selectedVideo 영상을 열고 첫 프레임에서 정지.
//   2) 클라이언트는 접속 + 준비가 끝나면 READY 송신.
//   3) 서버는 자기 준비 + expectedClientCount 만큼 READY 를 받으면 PLAY 0 브로드캐스트 후 자기도 재생.
//   4) 이후 서버는 syncIntervalSeconds 마다 SYNC 를 보내고, 영상은 각자 루프 재생.
//   5) 재생 중 클라이언트가 READY 를 보내오면(재접속·영상 변경) 그 클라이언트에게만 PLAY <현재시각>.
//   6) 설정창에서 영상을 바꾸면(SelectVideo) 그 PC 만 다시 연다.
//      - 서버가 바꾸면: 준비되는 대로 PLAY 0 을 다시 보내 전체가 처음부터 맞춰 시작.
//      - 클라이언트가 바꾸면: 준비되는 대로 READY → 서버가 현재 시각으로 합류시킴.
[DefaultExecutionOrder(100)] // Tcp*Manager 의 Start() 이후에 역할을 정하도록 늦게 실행
public class VideoSyncController : MonoBehaviour
{
    private const string MsgReady = "READY";
    private const string MsgPlay = "PLAY";
    private const string MsgSync = "SYNC";
    private const string MsgStatus = "STATUS";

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

    private VideoSyncJson cfg;

    // 서버 상태: READY 를 보낸 클라이언트.
    private readonly HashSet<int> readyClients = new HashSet<int>();
    private float nextSyncAt;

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

        if (IsServer)
            SetupServer();
        else
            SetupClient();

        Debug.Log($"[Sync] 역할={(IsServer ? "SERVER" : "CLIENT")} video={cfg.videoFolder}/{cfg.selectedVideo} " +
                  $"file={(string.IsNullOrEmpty(cfg.videoFileName) ? "(auto)" : cfg.videoFileName)} " +
                  $"clients={cfg.expectedClientCount} correction={cfg.driftCorrectionEnabled}");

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
        player.Pause();
        LoadVideo(cfg.selectedVideo);
        SelectedVideoChanged?.Invoke(cfg.selectedVideo);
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

    private void OnServerMessage(int clientId, string line)
    {
        string cmd = ParseCommand(line, out string arg);

        if (cmd == MsgReady)
        {
            readyClients.Add(clientId);
            Debug.Log($"[Sync] #{clientId} READY ({readyClients.Count}/{cfg.expectedClientCount})");

            if (IsPlaybackStarted)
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
            readyClients.Remove(clientId);
    }

    // 서버 자신과 필요한 수의 클라이언트가 모두 준비되면 동시에 재생을 시작한다.
    private void TryStartPlayback()
    {
        if (IsPlaybackStarted) return;
        if (!player.IsReady) return;
        if (readyClients.Count < cfg.expectedClientCount) return;

        Debug.Log("[Sync] 모두 준비됨 → 재생 시작");
        IsPlaybackStarted = true;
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
                    IsPlaybackStarted = true;
                    player.PlayFrom(startAt);
                    StartCoroutine(LogDisplayDiagnosticsLater());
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

        lastDriftMs = player.ApplyServerTime(serverTime, cfg.driftCorrectionEnabled, out lastAction);

        if (cfg.driftLogIntervalSeconds > 0f && Time.unscaledTime >= nextDriftLogAt)
        {
            nextDriftLogAt = Time.unscaledTime + cfg.driftLogIntervalSeconds;
            Debug.Log($"[Sync] drift={lastDriftMs:+0.0;-0.0}ms action={lastAction} rate={player.CurrentRate:F2} " +
                      $"server={serverTime:F3}s local={player.CurrentTime:F3}s");
        }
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
            ? $"{player.CurrentTime:F2}/{player.Duration:F2}s  {(player.IsPlaying ? "playing" : "paused")}  rate:{player.CurrentRate:F2}"
            : "loading...";

        string drift = IsServer ? string.Empty : $"\ndrift:{lastDriftMs:+0.0;-0.0}ms  action:{lastAction}";

        return $"[{role}] {net}\nvideo:{cfg.selectedVideo}  {video}{drift}";
    }
}
