#if NETFRAMEWORK
using UnityEngine;
using UnityEngine.Sprites;
using UnityEngine.UI;

namespace BeatRelay.ModMenu;

internal sealed class RoundedCoverMesh : BaseMeshEffect
{
    private Sprite? outlineSprite;
    private bool outlineOnly;

    public void SetCover(Sprite? sprite)
    {
        if (graphic is not Image image) return;

        outlineOnly = sprite == null || sprite.texture == null || sprite.rect.width <= 0f || sprite.rect.height <= 0f;
        if (outlineOnly)
        {
            // A valid sprite gives HMUI a texture and supplies the curved-canvas vertex data.
            if (outlineSprite == null)
            {
                var texture = Texture2D.whiteTexture;
                outlineSprite = Sprite.Create(texture, new Rect(0f, 0f, texture.width, texture.height),
                    new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            }

            image.sprite = outlineSprite;
            image.color = new Color(0.69f, 0.77f, 0.88f, 0.85f);
        }
        else
        {
            image.sprite = sprite;
            image.color = Color.white;
        }

        image.SetVerticesDirty();
    }

    protected override void OnDestroy()
    {
        if (outlineSprite != null) Destroy(outlineSprite);
        base.OnDestroy();
    }

    public override void ModifyMesh(VertexHelper vertices)
    {
        if (!IsActive() || vertices.currentVertCount == 0 || graphic is not Image image)
        {
            return;
        }

        var rect = image.GetPixelAdjustedRect();
        if (rect.width <= 0f || rect.height <= 0f)
        {
            return;
        }

        var sprite = image.overrideSprite;
        var uv = sprite == null ? Vector4.zero : DataUtility.GetOuterUV(sprite);
        var crop = Vector2.one;
        if (sprite != null)
        {
            var aspect = sprite.rect.width / sprite.rect.height;
            crop = new Vector2(Mathf.Min(1f, 1f / aspect), Mathf.Min(1f, aspect));
        }

        var vertex = UIVertex.simpleVert;
        vertices.PopulateUIVertex(ref vertex, 0);
        vertices.Clear();

        // Vertical strips retain enough vertices for the curved UI shader to bend the cover.
        const int Segments = 40;
        var radius = Mathf.Min(rect.width, rect.height) * 0.19f;
        if (outlineOnly)
        {
            vertex.uv0 = new Vector4((uv.x + uv.z) * 0.5f, (uv.y + uv.w) * 0.5f, 0f, 0f);
            DrawOutline(vertices, rect, radius, vertex);
            return;
        }

        for (var segment = 0; segment <= Segments; segment++)
        {
            var x = (float)segment / Segments;
            var edgeDistance = rect.width * Mathf.Min(x, 1f - x);
            var cornerX = Mathf.Max(0f, radius - edgeDistance);
            var inset = (radius - Mathf.Sqrt(Mathf.Max(0f, radius * radius - cornerX * cornerX))) / rect.height;
            AddVertex(x, 1f - inset);
            AddVertex(x, inset);
        }

        for (var segment = 0; segment < Segments; segment++)
        {
            var left = segment * 2;
            vertices.AddTriangle(left, left + 2, left + 1);
            vertices.AddTriangle(left + 2, left + 3, left + 1);
        }

        void AddVertex(float x, float y)
        {
            vertex.position = new Vector3(Mathf.Lerp(rect.xMin, rect.xMax, x), Mathf.Lerp(rect.yMin, rect.yMax, y), 0f);
            vertex.uv0 = new Vector4(
                Mathf.Lerp(uv.x, uv.z, 0.5f + (x - 0.5f) * crop.x),
                Mathf.Lerp(uv.y, uv.w, 0.5f + (y - 0.5f) * crop.y), 0f, 0f);
            vertex.uv1 = new Vector4(x, 1f - y, 0f, 0f);
            vertices.AddVert(vertex);
        }
    }

    // Paired outer and inner vertices leave the center transparent.
    private static void DrawOutline(VertexHelper vertices, Rect rect, float radius, UIVertex vertex)
    {
        const int cornerSteps = 10;
        const int straightSteps = 16;
        var thickness = Mathf.Min(rect.width, rect.height) * 0.025f;
        for (var corner = 0; corner < 4; corner++)
        {
            var center = new Vector2(
                corner == 0 || corner == 3 ? rect.xMax - radius : rect.xMin + radius,
                corner < 2 ? rect.yMax - radius : rect.yMin + radius);
            for (var step = 0; step <= cornerSteps; step++)
            {
                var angle = (corner + step / (float)cornerSteps) * Mathf.PI * 0.5f;
                var normal = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                AddPair(center, normal);
            }

            // The top and bottom edges also need intermediate vertices to bend with the canvas.
            if (corner == 0 || corner == 2)
            {
                var normal = corner == 0 ? Vector2.up : Vector2.down;
                var oppositeX = 2f * rect.center.x - center.x;
                for (var step = 1; step < straightSteps; step++)
                {
                    var x = Mathf.Lerp(center.x, oppositeX, step / (float)straightSteps);
                    AddPair(new Vector2(x, center.y), normal);
                }
            }
        }

        var count = vertices.currentVertCount;
        for (var outer = 0; outer < count; outer += 2)
        {
            var next = (outer + 2) % count;
            vertices.AddTriangle(outer, outer + 1, next);
            vertices.AddTriangle(next, outer + 1, next + 1);
        }

        void AddPair(Vector2 center, Vector2 normal)
        {
            for (var edge = 0; edge < 2; edge++)
            {
                var point = center + normal * (radius - edge * thickness);
                vertex.position = point;
                vertex.uv1 = new Vector4((point.x - rect.xMin) / rect.width, (rect.yMax - point.y) / rect.height, 0f, 0f);
                vertices.AddVert(vertex);
            }
        }
    }
}
#endif
