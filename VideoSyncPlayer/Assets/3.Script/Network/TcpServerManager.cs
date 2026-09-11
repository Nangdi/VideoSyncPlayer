using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;

// 클라이언트 접속을 받는 TCP 서버 매니저.
// JsonManager.tcpJson 의 port 로 TcpServerChannel 을 열고,
// 백그라운드에서 받은 메시지를 메인 스레드에서 이벤트로 다시 쏴준다.
public class TcpServerManager : MonoBehaviour
{
    private const int MaxRecentMessages = 20;

    public static TcpServerManager Instance { get; private set; }

    [Header("TCP 설정 오버라이드")]
    [Tooltip("켜면 인스펙터의 port 값을 사용한다. 끄면 JsonManager.tcpJson 을 사용.")]
    [SerializeField] private bool overrideJsonConfig = false;
    [SerializeField] private int overridePort = 5000;
    [SerializeField] private bool overrideAppendOutgoingLineEnding = true;

    [Header("실행 옵션")]
    [Tooltip("보통은 끄고 VideoSyncController 가 역할(server/client)에 따라 켠다.")]
    [SerializeField] private bool autoStart = false;

    // 백그라운드 스레드 → 메인 스레드 전달용 큐.
    private struct ReceivedItem { public int ClientId; public string Line; }
    private struct ClientChangedItem { public int ClientId; public bool Connected; public string EndPoint; }

    private readonly ConcurrentQueue<ReceivedItem> receivedQueue = new ConcurrentQueue<ReceivedItem>();
    private readonly ConcurrentQueue<ClientChangedItem> clientChangedQueue = new ConcurrentQueue<ClientChangedItem>();
    private readonly Queue<string> recentMessages = new Queue<string>();
    private readonly object recentLock = new object();

    private TcpServerChannel channel;
    private readonly HashSet<int> connectedClients = new HashSet<int>();

    // 클라이언트에게서 한 줄 메시지가 도착했을 때 (clientId, line).
    public event Action<int, string> MessageReceived;
    // 클라이언트 접속 상태가 바뀔 때 (clientId, connected).
    public event Action<int, bool> ClientConnectionChanged;

    public bool IsListening => channel != null && channel.IsListening;
    public int ConnectedClientCount => connectedClients.Count;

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
        if (autoStart)
            StartServer();
    }

    private void Update()
    {
        while (receivedQueue.TryDequeue(out ReceivedItem item))
        {
            AddRecentMessage($"[수신 #{item.ClientId}] {item.Line}");
            try
            {
                MessageReceived?.Invoke(item.ClientId, item.Line);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[TCP-S] MessageReceived 처리 중 예외: {ex}");
            }
        }

        while (clientChangedQueue.TryDequeue(out ClientChangedItem item))
        {
            if (item.Connected)
                connectedClients.Add(item.ClientId);
            else
                connectedClients.Remove(item.ClientId);

            AddRecentMessage(item.Connected
                ? $"[접속 #{item.ClientId}] {item.EndPoint}"
                : $"[끊김 #{item.ClientId}] {item.EndPoint}");
            try
            {
                ClientConnectionChanged?.Invoke(item.ClientId, item.Connected);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[TCP-S] ClientConnectionChanged 처리 중 예외: {ex}");
            }
        }
    }

    private void OnDestroy()
    {
        StopServer();

        if (Instance == this)
            Instance = null;
    }

    private void OnApplicationQuit()
    {
        StopServer();
    }

    public bool StartServer()
    {
        if (channel != null)
            return true;

        int port;
        bool appendNewline;

        if (overrideJsonConfig || JsonManager.instance == null || JsonManager.instance.tcpJson == null)
        {
            port = overridePort;
            appendNewline = overrideAppendOutgoingLineEnding;
        }
        else
        {
            TcpJson cfg = JsonManager.instance.tcpJson;
            port = cfg.port;
            appendNewline = cfg.appendOutgoingLineEnding;
        }

        Debug.Log($"[TCP-S] 서버 시작 port={port}");

        channel = new TcpServerChannel(port, appendNewline, EnqueueReceived, EnqueueClientChanged);
        if (!channel.Start())
        {
            channel = null;
            return false;
        }
        return true;
    }

    public void StopServer()
    {
        if (channel == null)
            return;

        channel.Stop();
        channel = null;
        connectedClients.Clear();
    }

    // 접속 중인 모든 클라이언트에게 한 줄을 보낸다.
    public int Broadcast(string message)
    {
        if (channel == null)
        {
            AddRecentMessage("[경고] 서버가 시작되지 않음");
            return 0;
        }

        int sent = channel.Broadcast(message);
        AddRecentMessage($"[송신 전체({sent})] {message}");
        return sent;
    }

    // 특정 클라이언트에게만 한 줄을 보낸다.
    public bool SendTo(int clientId, string message)
    {
        if (channel == null)
        {
            AddRecentMessage("[경고] 서버가 시작되지 않음");
            return false;
        }

        bool ok = channel.SendTo(clientId, message);
        AddRecentMessage(ok ? $"[송신 #{clientId}] {message}" : $"[실패 #{clientId}] {message}");
        return ok;
    }

    public IReadOnlyList<string> GetRecentMessagesSnapshot()
    {
        lock (recentLock)
            return new List<string>(recentMessages);
    }

    private void EnqueueReceived(int clientId, string line)
    {
        if (string.IsNullOrEmpty(line))
            return;

        receivedQueue.Enqueue(new ReceivedItem { ClientId = clientId, Line = line });
    }

    private void EnqueueClientChanged(int clientId, bool connected, string endPoint)
    {
        clientChangedQueue.Enqueue(new ClientChangedItem { ClientId = clientId, Connected = connected, EndPoint = endPoint });
    }

    private void AddRecentMessage(string message)
    {
        lock (recentLock)
        {
            recentMessages.Enqueue(message);
            while (recentMessages.Count > MaxRecentMessages)
                recentMessages.Dequeue();
        }
    }
}
