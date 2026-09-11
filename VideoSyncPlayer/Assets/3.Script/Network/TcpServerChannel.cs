using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

// 여러 클라이언트의 접속을 받는 TCP 서버 채널.
// 접속 수락, 클라이언트별 줄 단위 수신, 개별/전체 송신을 담당한다.
// TcpClientChannel 과 같은 줄 단위(UTF-8, \n) 프로토콜을 쓴다.
public class TcpServerChannel
{
    // 접속된 클라이언트 하나에 대한 소켓·스트림 묶음.
    private class ClientSession
    {
        public int Id;
        public TcpClient Client;
        public StreamReader Reader;
        public StreamWriter Writer;
        public readonly object WriterLock = new object();
        public string RemoteEndPoint;

        public bool IsConnected => Client != null && Client.Connected;
    }

    public int Port { get; }
    public bool AppendOutgoingLineEnding { get; }
    public bool IsListening => listener != null && isRunning;

    // 클라이언트에게서 한 줄을 받았을 때 (clientId, line). 호출 스레드는 백그라운드.
    private readonly Action<int, string> onMessage;
    // 클라이언트 접속/해제 (clientId, connected, remoteEndPoint). 호출 스레드는 백그라운드.
    private readonly Action<int, bool, string> onClientChanged;

    private TcpListener listener;
    private CancellationTokenSource cancellationTokenSource;
    private readonly Dictionary<int, ClientSession> sessions = new Dictionary<int, ClientSession>();
    private readonly object sessionsLock = new object();
    private int nextClientId = 1;
    private bool isRunning;

    public TcpServerChannel(int port, bool appendOutgoingLineEnding,
        Action<int, string> onMessage, Action<int, bool, string> onClientChanged)
    {
        Port = port;
        AppendOutgoingLineEnding = appendOutgoingLineEnding;
        this.onMessage = onMessage;
        this.onClientChanged = onClientChanged;
    }

    // 지정 포트로 대기를 시작하고, 백그라운드에서 접속을 계속 받는다.
    public bool Start()
    {
        if (isRunning)
            return true;

        try
        {
            listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
        }
        catch (Exception ex)
        {
            Debug.LogError($"[TCP-S] 포트 {Port} 대기 실패: {ex.Message}");
            listener = null;
            return false;
        }

        isRunning = true;
        cancellationTokenSource = new CancellationTokenSource();
        _ = AcceptLoopAsync(cancellationTokenSource.Token);
        Debug.Log($"[TCP-S] 포트 {Port} 대기 시작");
        return true;
    }

    public void Stop()
    {
        if (!isRunning)
            return;

        isRunning = false;

        if (cancellationTokenSource != null)
        {
            try { cancellationTokenSource.Cancel(); }
            catch { /* 이미 dispose 됐을 수 있음 */ }
            cancellationTokenSource.Dispose();
            cancellationTokenSource = null;
        }

        try { listener?.Stop(); } catch { /* ignore */ }
        listener = null;

        List<ClientSession> snapshot;
        lock (sessionsLock)
        {
            snapshot = new List<ClientSession>(sessions.Values);
            sessions.Clear();
        }

        foreach (var session in snapshot)
            CloseSession(session);
    }

    // 접속 중인 모든 클라이언트에게 한 줄을 보낸다. 성공한 클라이언트 수를 돌려준다.
    public int Broadcast(string message)
    {
        if (string.IsNullOrEmpty(message))
            return 0;

        List<ClientSession> snapshot;
        lock (sessionsLock)
            snapshot = new List<ClientSession>(sessions.Values);

        int sent = 0;
        foreach (var session in snapshot)
        {
            if (SendToSession(session, message))
                sent++;
        }
        return sent;
    }

    // 특정 클라이언트 한 곳에만 한 줄을 보낸다.
    public bool SendTo(int clientId, string message)
    {
        if (string.IsNullOrEmpty(message))
            return false;

        ClientSession session;
        lock (sessionsLock)
        {
            if (!sessions.TryGetValue(clientId, out session))
                return false;
        }

        return SendToSession(session, message);
    }

    public int ConnectedCount
    {
        get
        {
            lock (sessionsLock)
                return sessions.Count;
        }
    }

    public List<int> GetClientIds()
    {
        lock (sessionsLock)
            return new List<int>(sessions.Keys);
    }

    private bool SendToSession(ClientSession session, string message)
    {
        lock (session.WriterLock)
        {
            if (session.Writer == null || !session.IsConnected)
                return false;

            try
            {
                if (AppendOutgoingLineEnding)
                    session.Writer.WriteLine(message);
                else
                    session.Writer.Write(message);

                session.Writer.Flush();
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[TCP-S] #{session.Id} 송신 실패: {ex.Message}");
                return false;
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener != null)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (ObjectDisposedException)
            {
                break; // Stop() 으로 listener 가 닫힘
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                    break;

                Debug.LogWarning($"[TCP-S] 접속 수락 오류: {ex.Message}");
                continue;
            }

            var session = new ClientSession
            {
                Id = Interlocked.Increment(ref nextClientId) - 1,
                Client = client,
                RemoteEndPoint = client.Client.RemoteEndPoint?.ToString() ?? "?",
            };

            try
            {
                client.NoDelay = true; // 짧은 제어 메시지 위주라 Nagle 을 끈다
                NetworkStream stream = client.GetStream();
                session.Reader = new StreamReader(stream, Encoding.UTF8);
                lock (session.WriterLock)
                {
                    session.Writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[TCP-S] 세션 초기화 실패: {ex.Message}");
                CloseSession(session);
                continue;
            }

            lock (sessionsLock)
                sessions[session.Id] = session;

            Debug.Log($"[TCP-S] #{session.Id} 접속 {session.RemoteEndPoint}");
            onClientChanged?.Invoke(session.Id, true, session.RemoteEndPoint);

            _ = ReceiveLoopAsync(session, token);
        }
    }

    private async Task ReceiveLoopAsync(ClientSession session, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && session.IsConnected)
            {
                string line = await ReadLineAsync(session.Reader, token);

                if (line == null)
                    break; // 상대가 정상 종료했거나 취소됨

                onMessage?.Invoke(session.Id, line);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Debug.LogWarning($"[TCP-S] #{session.Id} 수신 오류: {ex.Message}");
        }
        finally
        {
            bool removed;
            lock (sessionsLock)
                removed = sessions.Remove(session.Id);

            CloseSession(session);

            if (removed)
            {
                Debug.Log($"[TCP-S] #{session.Id} 끊김 {session.RemoteEndPoint}");
                onClientChanged?.Invoke(session.Id, false, session.RemoteEndPoint);
            }
        }
    }

    // ReadLineAsync가 취소 토큰을 직접 받지 못하므로 Task.WhenAny로 감싼다.
    private async Task<string> ReadLineAsync(StreamReader streamReader, CancellationToken token)
    {
        Task<string> readTask = streamReader.ReadLineAsync();
        Task cancelTask = Task.Delay(Timeout.Infinite, token);
        Task completed = await Task.WhenAny(readTask, cancelTask);

        if (completed == cancelTask)
            return null;

        return await readTask;
    }

    private void CloseSession(ClientSession session)
    {
        lock (session.WriterLock)
        {
            try { session.Writer?.Dispose(); } catch { /* ignore */ }
            session.Writer = null;
        }

        try { session.Reader?.Dispose(); } catch { /* ignore */ }
        session.Reader = null;

        try { session.Client?.Close(); } catch { /* ignore */ }
        session.Client = null;
    }
}
