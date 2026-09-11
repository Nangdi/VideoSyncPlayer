using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;

// 영상 동기 재생 총괄. video.json 의 mode 에 따라 서버/클라이언트 역할을 맡는다.
//
// [프로토콜] 줄 단위 텍스트 (TcpClientChannel / TcpServerChannel)
//   클라이언트 → 서버 : READY               영상이 열리고 첫 프레임 준비됨 (재접속 때마다 다시 보냄)
//   서버 → 클라이언트 : PLAY <초>           해당 시각부터 재생 시작 (최초 시작은 0, 늦게 합류하면 현재 시각)
//   서버 → 클라이언트 : SYNC <초>           서버의 현재 재생 시각. 클라이언트는 이걸 기준으로 드리프트 보정
//
// [흐름]
//   1) 서버/클라이언트 모두 부팅 시 영상을 열고 첫 프레임에서 정지.
//   2) 클라이언트는 접속 + 준비가 끝나면 READY 송신.
//   3) 서버는 자기 준비 + expectedClientCount 만큼 READY 를 받으면 PLAY 0 브로드캐스트 후 자기도 재생.
//   4) 이후 서버는 syncIntervalSeconds 마다 SYNC 를 보내고, 영상은 각자 루프 재생.
//   5) 재생 중 클라이언트가 READY 를 보내오면(재접속) 그 클라이언트에게만 PLAY <현재시각>.
[DefaultExecutionOrder(100)] // Tcp*Manager 의 Start() 이후에 역할을 정하도록 늦게 실행
public class VideoSyncController : MonoBehaviour
{
    private const string MsgReady = "READY";
    private const string MsgPlay = "PLAY";
    private const string MsgSync = "SYNC";

    [Header("연결")]
    [SerializeField] private SyncVideoPlayer player;
    [Tooltip("상태 표시용(선택). 비워두면 표시하지 않는다.")]
    [SerializeField] private TMP_Text statusText;

    [Header("테스트 키 (서버 전용)")]
    [SerializeField] private bool enableKeyboardTest = true;
    [Tooltip("모두 처음부터 다시 재생")]
    [SerializeField] private KeyCode restartKey = KeyCode.F5;

    public bool IsServer { get; private set; }
    public bool IsPlaybackStarted { get; private set; }

    private VideoSyncJson cfg;

    // 서버 상태
    private readonly HashSet<int> readyClients = new HashSet<int>();
    private float nextSyncAt;

    // 클라이언트 상태
    private bool readySent;
    private double lastDriftMs;
    private string lastAction = "-";
    private float nextDriftLogAt;

    private float nextStatusAt;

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

        Debug.Log($"[Sync] 역할={(IsServer ? "SERVER" : "CLIENT")} folder={cfg.videoFolder} file={(string.IsNullOrEmpty(cfg.videoFileName) ? "(auto)" : cfg.videoFileName)} " +
                  $"clients={cfg.expectedClientCount} correction={cfg.driftCorrectionEnabled}");

        player.Load(cfg.videoFolder, cfg.videoFileName, cfg.audioEnabled);
    }

    private void OnDestroy()
    {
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

        if (statusText != null && Time.unscaledTime >= nextStatusAt)
        {
            nextStatusAt = Time.unscaledTime + 0.25f;
            statusText.text = BuildStatusText();
        }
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

        if (enableKeyboardTest && Input.GetKeyDown(restartKey))
            RestartAll();
    }

    private void OnServerMessage(int clientId, string line)
    {
        string cmd = ParseCommand(line, out _);

        if (cmd == MsgReady)
        {
            readyClients.Add(clientId);
            Debug.Log($"[Sync] #{clientId} READY ({readyClients.Count}/{cfg.expectedClientCount})");

            if (IsPlaybackStarted)
            {
                // 재생 중 합류 → 그 클라이언트만 현재 시각부터 따라오게 한다.
                TcpServerManager.Instance?.SendTo(clientId, FormatTimeMessage(MsgPlay, player.CurrentTime));
            }
            else
            {
                TryStartPlayback();
            }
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
    }

    // 접속 중인 모두를 처음부터 다시 재생시킨다 (테스트/운영 편의).
    public void RestartAll()
    {
        if (!IsServer || !player.IsReady) return;

        Debug.Log("[Sync] 처음부터 다시 재생");
        IsPlaybackStarted = true;
        TcpServerManager.Instance?.Broadcast(FormatTimeMessage(MsgPlay, 0.0));
        player.PlayFrom(0.0);
        nextSyncAt = Time.unscaledTime + Mathf.Max(0.1f, cfg.syncIntervalSeconds);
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

        return $"[{role}] {net}\n{video}{drift}";
    }
}
