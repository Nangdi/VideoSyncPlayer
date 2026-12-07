using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// 설정창(SettingsPanelUI)에 노출되는 런타임 설정.
// public bool 필드를 추가하면 설정창에서 토글로 다룰 수 있다.
[Serializable]
public class GameSettingData
{
    // Unity 빌드 창을 항상 맨 위로 띄울지 여부.
    public bool useUnityOnTop;
    // 마우스 커서 표시 여부. false면 커서를 숨긴다(키오스크/전시용).
    public bool showMouseCursor;
}

// 프로젝트별로 실행 중에 바뀌는 데이터를 담는 곳 (Setting.json).
[Serializable]
public class GameDynamicData
{
}

[Serializable]
public class PortConfig
{
    public int controllerId;
    public string com;
    public int baudLate;
    // RS232 사용 여부. false면 해당 컨트롤러는 포트를 열지 않는다.
    public bool enabled = true;
}

[Serializable]
public class PortJson
{
    // 컨트롤러별 전용 포트 목록. 필요한 만큼 port.json 에서 늘려 쓴다.
    public List<PortConfig> ports = new List<PortConfig>
    {
        new PortConfig { controllerId = 1, com = "COM1", baudLate = 19200, enabled = false },
    };
}

[Serializable]
public class TcpJson
{
    // 메인 서버 접속 주소와 포트
    public string host = "127.0.0.1";
    public int port = 5000;
    // 끊겼을 때 재시도 간격(초). 0 이하이면 재연결 시도하지 않음.
    public float reconnectIntervalSeconds = 3f;
    // 송신 메시지 끝에 줄바꿈을 자동으로 붙일지 여부
    public bool appendOutgoingLineEnding = true;
}

// 영상 동기 재생 설정 (video.json).
// 서버/클라이언트 공통으로 같은 파일을 쓰되 mode 만 PC 별로 다르게 둔다.
[Serializable]
public class VideoSyncJson
{
    // "server" 또는 "client". 서버는 tcp.json 의 port 로 대기하고, 클라이언트는 host:port 로 접속한다.
    public string mode = "client";
    // 서버가 재생을 시작하기 전에 기다릴 클라이언트 수 (서버 자신 제외).
    public int expectedClientCount = 2;
    // 영상 루트 폴더 (StreamingAssets 기준). 이 아래에 1, 2, 3 ... 하위 폴더를 두고 폴더마다 영상 하나씩 넣는다.
    public string videoFolder = "video";
    // 이 PC 가 재생할 하위 폴더 이름 (예: "1"). PC 마다 다르게 두며 설정창(ESC)에서 바꿀 수 있다.
    public string selectedVideo = "1";
    // 하위 폴더 안에서 재생할 파일명. 비워두면 폴더 안의 첫 번째 영상 파일(이름순)을 자동으로 사용한다.
    public string videoFileName = "";
    // 이 PC 에서 오디오를 낼지 여부. 벽 전체에서 한 대만 켜두는 것을 권장.
    public bool audioEnabled = true;
    // 서버가 SYNC 메시지를 보내는 간격(초).
    public float syncIntervalSeconds = 1f;
    // 켜면 영상이 끝날 때마다 모든 PC 가 첫 프레임에서 기다렸다가 서버 신호로 함께 다시 시작한다.
    // 재생 중에는 Seek·속도 보정을 하지 않고(driftCorrectionEnabled 무시) 오차만 로그로 남긴다.
    // 끄면 각자 루프 재생하고 driftCorrectionEnabled 설정을 따른다. 모든 PC 를 같은 값으로 둔다.
    public bool loopResyncEnabled = true;
    // 루프 재동기화 때 서버가 준비 안 된 클라이언트를 기다리는 최대 시간(초). 넘으면 있는 PC 끼리 다시 시작한다.
    public float loopResyncTimeoutSeconds = 5f;
    // 클라이언트가 재생 중에 서버 시각에 맞춰 스스로 보정할지 여부. loopResyncEnabled 가 꺼져 있을 때만 쓴다.
    public bool driftCorrectionEnabled = false;
    // 이 값(ms) 이상 벌어지면 재생 속도를 살짝 조절해 따라붙는다.
    public float rateAdjustThresholdMs = 40f;
    // 이 값(ms) 이상 벌어지면 Seek 로 바로 맞춘다.
    public float seekThresholdMs = 150f;
    // 속도 보정 폭. 0.03 이면 0.97~1.03 배속 사이에서 조절.
    public float rateAdjustAmount = 0.03f;
    // 오차를 로그로 남기는 간격(초). 0 이하이면 남기지 않음.
    public float driftLogIntervalSeconds = 5f;

    public bool IsServer => string.Equals(mode, "server", StringComparison.OrdinalIgnoreCase);
}

// LED 디스플레이 단독 재생 설정 (led.json). LedScene 의 설정창(ESC)에서 바꿀 수 있다.
[Serializable]
public class LedJson
{
    // 출력 해상도
    public int screenWidth = 3840;
    public int screenHeight = 2160;
    public bool fullScreen = true;
    // 영상 영역 (왼쪽 위 기준, 픽셀)
    public int videoX = 0;
    public int videoY = 0;
    public int videoWidth = 3268;
    public int videoHeight = 1720;
    // 설정창 방향키 조절 시 가로세로를 비율 유지하며 함께 바꿀지 여부
    public bool linkAspect = false;
    // 영상 폴더 (StreamingAssets 기준). 파일명이 비어 있으면 폴더 안의 첫 번째 영상.
    public string videoFolder = "led";
    public string videoFileName = "";
    public bool audioEnabled = true;
}

public class JsonManager : MonoBehaviour
{
    public static JsonManager instance;
    public GameSettingData gameSettingData = new GameSettingData();
    public PortJson portJson = new PortJson();
    public TcpJson tcpJson = new TcpJson();
    public VideoSyncJson videoSyncJson = new VideoSyncJson();
    public GameDynamicData gameDynamicData = new GameDynamicData();

    private string gameDataPath;
    private string gameDynamicDataPath;
    private string portPath;
    private string tcpPath;
    private string videoSyncPath;

    public string GameDataPath => gameDataPath;

    // 싱글톤을 초기화하고 JSON 파일에서 런타임 설정 데이터를 불러옵니다.
    private void Awake()
    {
        if (instance == null)
        {
            instance = this;
            DontDestroyOnLoad(gameObject);
        }
        else if (instance != this)
        {
            Destroy(gameObject);
            return;
        }

        portPath = Path.Combine(Application.streamingAssetsPath, "port.json");
        tcpPath = Path.Combine(Application.streamingAssetsPath, "tcp.json");
        videoSyncPath = Path.Combine(Application.streamingAssetsPath, "video.json");
        gameDynamicDataPath = Path.Combine(Application.streamingAssetsPath, "Setting.json");
        gameDataPath = Path.Combine(Application.persistentDataPath, "gameSettingData.json");

        gameSettingData ??= new GameSettingData();
        gameDynamicData ??= new GameDynamicData();
        portJson ??= new PortJson();
        tcpJson ??= new TcpJson();
        videoSyncJson ??= new VideoSyncJson();

        gameSettingData = LoadData(gameDataPath, gameSettingData);
        gameDynamicData = LoadData(gameDynamicDataPath, gameDynamicData);
        portJson = LoadData(portPath, portJson);
        tcpJson = LoadData(tcpPath, tcpJson);
        videoSyncJson = LoadData(videoSyncPath, videoSyncJson);
    }

    // 현재 게임 설정 데이터를 gameSettingData.json 파일에 저장합니다.
    public void SaveGameSettingData()
    {
        SaveData(gameSettingData, gameDataPath);
    }

    // 영상 동기 설정(선택된 영상 등)을 video.json 에 저장합니다.
    public void SaveVideoSyncData()
    {
        SaveData(videoSyncJson, videoSyncPath);
    }

    // 지정한 경로에 JSON 파일을 생성하거나 덮어씁니다.
    public static void SaveData<T>(T jsonObject, string path) where T : new()
    {
        if (jsonObject == null)
            jsonObject = new T();

        string directoryPath = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directoryPath) && !Directory.Exists(directoryPath))
            Directory.CreateDirectory(directoryPath);

        string json = JsonUtility.ToJson(jsonObject, true);
        File.WriteAllText(path, json);
        Debug.Log($"Saved JSON: {path}");
    }

    // JSON 파일을 읽고, 파일이 없으면 기본값으로 새 파일을 만듭니다.
    // FromJsonOverwrite를 사용해 json에 없는 필드는 인스턴스 기본값을 유지한다.
    // (예: 기존 port.json에 enabled 필드가 없어도 PortConfig.enabled = true 가 보존됨)
    public static T LoadData<T>(string path, T data) where T : new()
    {
        if (data == null) data = new T();

        if (!File.Exists(path))
        {
            Debug.LogWarning($"JSON file does not exist. Creating a new file: {path}");
            SaveData(data, path);
            return data;
        }

        Debug.Log($"Loaded JSON: {path}");
        string json = File.ReadAllText(path);
        JsonUtility.FromJsonOverwrite(json, data);
        return data;
    }
}
