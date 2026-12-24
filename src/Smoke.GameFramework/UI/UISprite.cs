using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.UI;

/// <summary>Aspect-preserving sprite fit within a UI box.</summary>
public static class UISprite
{
    public static bool TryDraw(UIDrawList ui, Vector4 uvRect, float aspectRatio,
        float x, float y, float w, float h, bool rotated90, UIColorRgba tint, float padding)
    {
        var boxW = MathF.Max(w - padding * 2f, 4f);
        var boxH = MathF.Max(h - padding * 2f, 4f);
        var aspect = MathF.Max(aspectRatio, 0.05f);

        float drawW, drawH;
        if (rotated90)
        {
            drawH = MathF.Min(boxW, boxH / aspect);
            drawW = drawH * aspect;
        }
        else
        {
            drawW = MathF.Min(boxW, boxH * aspect);
            drawH = drawW / aspect;
        }

        var cx = x + w * 0.5f;
        var cy = y + h * 0.5f;
        var min = new Vector2(cx - drawW * 0.5f, cy - drawH * 0.5f);
        var max = new Vector2(cx + drawW * 0.5f, cy + drawH * 0.5f);
        return ui.TryAddPanel(UIPanelQuad.CreateSprite(
            min, max, uvRect, tint, rotated90 ? MathF.PI * 0.5f : 0f));
    }
}
