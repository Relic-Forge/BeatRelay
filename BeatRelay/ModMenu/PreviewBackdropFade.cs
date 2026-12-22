#if NETFRAMEWORK
using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BeatRelay.ModMenu;

// Dim opaque scenery before the transparent menu canvases and BeatRelay rows.
internal sealed class PreviewBackdropFade : IDisposable
{
    private readonly MeshRenderer renderer;
    private readonly Mesh mesh;
    private readonly Material material;
    private bool fading;

    public PreviewBackdropFade(Scene scene)
    {
        var plane = new GameObject("BeatRelay backdrop fade");
        plane.SetActive(false);
        SceneManager.MoveGameObjectToScene(plane, scene);

        mesh = new Mesh
        {
            name = "BeatRelay backdrop",
            vertices = new[]
            {
                new Vector3(-1f, -1f, 0f), new Vector3(-1f, 1f, 0f),
                new Vector3(1f, 1f, 0f), new Vector3(1f, -1f, 0f)
            },
            colors = new[] { Color.white, Color.white, Color.white, Color.white },
            triangles = new[] { 0, 1, 2, 0, 2, 3 }
        };
        material = new Material(Shader.Find("UI/Default") ?? Canvas.GetDefaultCanvasMaterial().shader)
        {
            name = "BeatRelay backdrop dimmer", renderQueue = 2999
        };
        material.SetFloat("_ColorMask", (float)(ColorWriteMask.All & ~ColorWriteMask.Alpha));
        plane.AddComponent<MeshFilter>().sharedMesh = mesh;
        renderer = plane.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        renderer.allowOcclusionWhenDynamic = false;
        renderer.sortingOrder = -1;
    }

    public void SetOpacity(float opacity)
    {
        if (renderer != null && opacity > 0f)
            material.color = new Color(0.009f, 0.014f, 0.023f, opacity);

        var visible = renderer != null && opacity > 0f;
        if (visible == fading) return;
        fading = visible;
        if (visible) Camera.onPreCull += PositionPlane;
        else Camera.onPreCull -= PositionPlane;
        if (renderer != null) renderer.gameObject.SetActive(visible);
    }

    private void PositionPlane(Camera camera)
    {
        if (renderer == null)
        {
            SetOpacity(0f);
            return;
        }

        renderer.enabled = camera.cameraType == CameraType.Game;
        if (!renderer.enabled) return;

        // Reposition before each camera culls, including a separate desktop view.
        // Overscan covers asymmetric eye frusta and the offset from the head to each eye.
        var distance = camera.nearClipPlane + 0.05f;
        var halfHeight = camera.orthographic ? camera.orthographicSize : distance * Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f);
        var extent = 2f * halfHeight * Mathf.Max(1f, camera.aspect) + 0.5f;
        var view = camera.transform;
        var plane = renderer.transform;
        plane.SetPositionAndRotation(view.position + view.forward * distance, view.rotation);
        plane.localScale = new Vector3(extent, extent, 1f);
    }

    public void Dispose()
    {
        SetOpacity(0f);
        if (renderer != null) Object.Destroy(renderer.gameObject);
        Object.Destroy(mesh);
        Object.Destroy(material);
    }
}
#endif
