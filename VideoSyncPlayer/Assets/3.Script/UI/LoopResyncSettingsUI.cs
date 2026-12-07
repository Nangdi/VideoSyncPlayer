using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

// 설정창에서 루프 재동기화 사용 여부와 서버 대기 시간을 바꾸는 항목.
// 설정창(SettingsPanelUI 의 panelRoot) 안에 둔다 (Tools > VideoSync > 씬 자동 세팅 으로 생성됨).
// 값은 바꾸는 즉시 적용되고 이 PC 의 video.json 에 저장된다. 모든 PC 를 같은 값으로 둔다.
public class LoopResyncSettingsUI : MonoBehaviour
{
    [SerializeField] private Toggle enabledToggle;
    [SerializeField] private InputField timeoutInput;

    private void OnEnable()
    {
        Refresh();

        if (enabledToggle != null)
            enabledToggle.onValueChanged.AddListener(OnEnabledChanged);
        if (timeoutInput != null)
            timeoutInput.onEndEdit.AddListener(OnTimeoutEdited);
    }

    private void OnDisable()
    {
        if (enabledToggle != null)
            enabledToggle.onValueChanged.RemoveListener(OnEnabledChanged);
        if (timeoutInput != null)
            timeoutInput.onEndEdit.RemoveListener(OnTimeoutEdited);
    }

    // 리스너를 붙이기 전에 불리므로 값을 넣어도 저장이 일어나지 않는다.
    private void Refresh()
    {
        var controller = VideoSyncController.Instance;
        if (controller == null)
            return;

        if (enabledToggle != null)
            enabledToggle.isOn = controller.LoopResyncEnabled;
        if (timeoutInput != null)
            timeoutInput.text = FormatSeconds(controller.LoopResyncTimeoutSeconds);
    }

    private void OnEnabledChanged(bool value)
    {
        VideoSyncController.Instance?.SetLoopResyncEnabled(value);
    }

    private void OnTimeoutEdited(string text)
    {
        var controller = VideoSyncController.Instance;
        if (controller == null)
            return;

        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float seconds))
            controller.SetLoopResyncTimeout(seconds);
        else
            Debug.LogWarning($"[LoopResync] 대기 시간 값이 올바르지 않습니다: {text}", this);

        // 잘못된 값이나 최소값으로 바뀐 값도 실제 적용된 값으로 다시 보여 준다.
        timeoutInput.text = FormatSeconds(controller.LoopResyncTimeoutSeconds);
    }

    private static string FormatSeconds(float seconds)
    {
        return seconds.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
