#if NETFRAMEWORK
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace BeatRelay.ModMenu;

internal sealed class CustomizerFeedback
{
    private const float SlideDistance = 7f;
    private const float SlideDuration = 0.18f;
    private static readonly MethodInfo? PlayGameClick = typeof(BasicUIAudioManager).GetMethod(
        "HandleButtonClickEvent", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly HashSet<Button> clickButtons = new();
    private BasicUIAudioManager? audioManager;
    private Coroutine? slide;
    private RectTransform? slidingPage;
    private float pageRestX;

    public void AttachClickSounds(MonoBehaviour view)
    {
        clickButtons.RemoveWhere(button => button == null);
        foreach (var button in view.GetComponentsInChildren<Button>(includeInactive: true))
        {
            // BSML clones a game button, which may already carry its native click signal.
            if (button.name == "BSMLButton" && !HasNativeClick(button) && clickButtons.Add(button))
            {
                button.onClick.AddListener(PlayClick);
            }
        }
    }

    public void SlideIn(MonoBehaviour view, RectTransform? page, bool forward)
    {
        Reset(view);
        if (page == null || !page.gameObject.activeInHierarchy || !view.isActiveAndEnabled)
        {
            return;
        }

        slidingPage = page;
        pageRestX = page.anchoredPosition.x;
        var offset = forward ? SlideDistance : -SlideDistance;
        SetPageX(page, pageRestX + offset);
        slide = view.StartCoroutine(AnimatePage(view, page, offset));
    }

    public void Reset(MonoBehaviour view)
    {
        if (slide != null)
        {
            view.StopCoroutine(slide);
        }

        RestorePage();
    }

    private static bool HasNativeClick(Button button)
    {
        if (button.GetComponent("SignalOnUIButtonClick") != null)
        {
            return true;
        }

        var click = button.onClick;
        for (var i = 0; i < click.GetPersistentEventCount(); i++)
        {
            if (click.GetPersistentListenerState(i) == UnityEventCallState.Off)
            {
                continue;
            }

            var target = click.GetPersistentTarget(i);
            var method = click.GetPersistentMethodName(i);
            if ((target is BasicUIAudioManager && method == "HandleButtonClickEvent") ||
                (target != null && target.GetType().Name == "Signal" && method == "Raise"))
            {
                return true;
            }
        }

        return false;
    }

    private void PlayClick()
    {
        if (PlayGameClick == null)
        {
            return;
        }

        if (audioManager == null || !audioManager.isActiveAndEnabled)
        {
            audioManager = null;
            foreach (var candidate in UnityEngine.Object.FindObjectsByType<BasicUIAudioManager>(FindObjectsSortMode.None))
            {
                if (candidate.isActiveAndEnabled)
                {
                    audioManager = candidate;
                    break;
                }
            }
        }

        if (audioManager != null)
        {
            PlayGameClick.Invoke(audioManager, null);
        }
    }

    private IEnumerator AnimatePage(MonoBehaviour view, RectTransform page, float offset)
    {
        var elapsed = 0f;
        while (elapsed < SlideDuration)
        {
            yield return null;
            if (page == null || !page.gameObject.activeInHierarchy || !view.isActiveAndEnabled)
            {
                break;
            }

            elapsed += Time.unscaledDeltaTime;
            var remaining = 1f - Mathf.Clamp01(elapsed / SlideDuration);
            SetPageX(page, pageRestX + offset * remaining * remaining * remaining);
        }

        RestorePage();
    }

    private void RestorePage()
    {
        if (slidingPage != null)
        {
            SetPageX(slidingPage, pageRestX);
        }

        slidingPage = null;
        slide = null;
    }

    private static void SetPageX(RectTransform page, float x)
    {
        var position = page.anchoredPosition;
        position.x = x;
        page.anchoredPosition = position;
    }
}
#endif
