using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

// 설정창에서 이 PC 가 재생할 영상(StreamingAssets/video 의 하위 폴더 1, 2, 3 ...)을 고르는 드롭다운.
// 설정창(SettingsPanelUI 의 panelRoot) 안의 Dropdown 에 연결한다 (Tools > VideoSync > 씬 자동 세팅 으로 생성됨).
// PC 마다 다른 영상을 틀 수 있으며, 선택은 이 PC 의 video.json 에 저장된다.
public class VideoSelectUI : MonoBehaviour
{
    [SerializeField] private Dropdown dropdown;

    private readonly List<string> folders = new List<string>();
    private bool syncing; // 코드로 값을 바꾸는 동안 onValueChanged 가 SelectVideo 를 부르지 않게 막는다

    private void Awake()
    {
        if (dropdown == null)
            dropdown = GetComponentInChildren<Dropdown>(true);
    }

    private void OnEnable()
    {
        // 패널이 열릴 때마다 폴더 목록과 현재 선택을 다시 읽는다 (폴더를 나중에 추가해도 반영).
        Refresh();

        if (dropdown != null)
            dropdown.onValueChanged.AddListener(OnDropdownChanged);

        var controller = VideoSyncController.Instance;
        if (controller != null)
            controller.SelectedVideoChanged += OnSelectedVideoChanged;
    }

    private void OnDisable()
    {
        if (dropdown != null)
            dropdown.onValueChanged.RemoveListener(OnDropdownChanged);

        var controller = VideoSyncController.Instance;
        if (controller != null)
            controller.SelectedVideoChanged -= OnSelectedVideoChanged;
    }

    // 폴더 목록 → 드롭다운 옵션, 현재 선택 → 드롭다운 값.
    public void Refresh()
    {
        if (dropdown == null)
        {
            Debug.LogWarning("[VideoSelect] Dropdown 이 연결되지 않았습니다.", this);
            return;
        }

        var controller = VideoSyncController.Instance;
        folders.Clear();
        if (controller != null)
            folders.AddRange(controller.GetAvailableVideos());

        syncing = true;
        dropdown.ClearOptions();
        if (folders.Count == 0)
        {
            dropdown.options.Add(new Dropdown.OptionData("(영상 폴더 없음)"));
            dropdown.value = 0;
            dropdown.interactable = false;
        }
        else
        {
            dropdown.AddOptions(folders);
            int index = controller != null ? folders.IndexOf(controller.SelectedVideo) : -1;
            dropdown.value = Mathf.Max(0, index);
            dropdown.interactable = controller != null;
        }
        dropdown.RefreshShownValue();
        syncing = false;
    }

    private void OnDropdownChanged(int index)
    {
        if (syncing) return;
        if (index < 0 || index >= folders.Count) return;

        VideoSyncController.Instance?.SelectVideo(folders[index]);
    }

    private void OnSelectedVideoChanged(string folderName)
    {
        if (dropdown == null) return;

        int index = folders.IndexOf(folderName);
        if (index < 0)
        {
            Refresh();
            return;
        }

        syncing = true;
        dropdown.value = index;
        dropdown.RefreshShownValue();
        syncing = false;
    }
}
