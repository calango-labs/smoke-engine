using Smoke.Extensions;

namespace Smoke.UI;

/// <summary>
/// Zero-allocation vertical scroll viewport state with clamped offsets, item visibility scrolling,
/// and scrollbar thumb geometry computation.
/// </summary>
public struct UIScrollViewport
{
    private float _viewportHeight;
    private float _contentHeight;
    private float _scrollOffset;

    public readonly float ViewportHeight => _viewportHeight;
    public readonly float ContentHeight => _contentHeight;
    public readonly float ScrollOffset => _scrollOffset;
    public readonly float MaxScrollOffset => MathF.Max(0f, _contentHeight - _viewportHeight);
    public readonly bool CanScroll => MaxScrollOffset > 0.5f;
    public readonly float NormalizedScroll => MaxScrollOffset > 0f ? Math.Clamp(_scrollOffset / MaxScrollOffset, 0f, 1f) : 0f;

    public void Configure(float viewportHeight, float contentHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(viewportHeight);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(contentHeight);

        _viewportHeight = viewportHeight;
        _contentHeight = contentHeight;
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, MaxScrollOffset);
    }

    public void ScrollBy(float delta)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(delta);
        _scrollOffset = Math.Clamp(_scrollOffset + delta, 0f, MaxScrollOffset);
    }

    public void ScrollTo(float offset)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(offset);
        _scrollOffset = Math.Clamp(offset, 0f, MaxScrollOffset);
    }

    /// <summary>Adjusts <see cref="ScrollOffset"/> by the minimum amount needed so [itemTop, itemTop + itemHeight] is visible.</summary>
    public void EnsureVisible(float itemTop, float itemHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(itemTop);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(itemHeight);

        if (itemTop < _scrollOffset)
            _scrollOffset = Math.Clamp(itemTop, 0f, MaxScrollOffset);
        else if (itemTop + itemHeight > _scrollOffset + _viewportHeight)
            _scrollOffset = Math.Clamp(itemTop + itemHeight - _viewportHeight, 0f, MaxScrollOffset);
    }

    /// <summary>Computes the proportional scrollbar thumb rectangle inside <paramref name="trackRect"/>.</summary>
    public readonly UIRect ComputeScrollbarThumb(UIRect trackRect, float minThumbHeight = 20f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(minThumbHeight);
        if (_contentHeight <= _viewportHeight || _contentHeight <= 0f || trackRect.Height <= 0f)
            return trackRect;

        var visibleRatio = Math.Clamp(_viewportHeight / _contentHeight, 0f, 1f);
        var thumbHeight = Math.Clamp(trackRect.Height * visibleRatio, MathF.Min(minThumbHeight, trackRect.Height), trackRect.Height);
        var travel = trackRect.Height - thumbHeight;
        var thumbY = trackRect.Y + travel * NormalizedScroll;
        return new UIRect(trackRect.X, thumbY, trackRect.Width, thumbHeight);
    }
}
