#if NETFRAMEWORK
using BeatRelay.UI;
using UnityEngine;
using UnityEngine.EventSystems;

namespace BeatRelay.ModMenu;

// Observe the same press target as the native slider. A stationary drag
// produces no value changes, but must still keep the preview visible.
internal sealed class SizePreviewPress : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
{
    internal PositionPreviewMotion? Placement { get; set; }
    private int? pointer;
    internal bool Pressed => pointer.HasValue;

    public void OnPointerDown(PointerEventData data)
    {
        if (data.button != PointerEventData.InputButton.Left) return;
        pointer = data.pointerId;
        Placement?.Begin();
    }

    public void OnPointerUp(PointerEventData data)
    {
        if (data.pointerId != pointer) return;
        Cancel();
        Placement?.ExtendIfActive();
    }

    internal void Cancel() => pointer = null;
    private void OnDisable() => Cancel();
}
#endif
