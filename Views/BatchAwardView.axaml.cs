using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Pyrite.Services;
using Pyrite.ViewModels;
using System;

namespace Pyrite.Views;

public partial class BatchAwardView : UserControl
{
    private static readonly TimeSpan NameScrollStartDelay = TimeSpan.FromSeconds(2);
    private CompositionVisual? _nameVisual;
    private bool _isAttachedToVisualTree;
    private double _nameLoopHeight;
    private int _scrollVersion;

    public BatchAwardView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            UpdateCanvasWidth();
            UpdateColumnWidths();
            ResetNameScrolling();
        };
        SizeChanged += (_, _) => UpdateCanvasWidth();
        // Check measured text after layout, including font fallback, wrapping and batch changes.
        LayoutUpdated += (_, _) => UpdateNameScrolling();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void UpdateCanvasWidth()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        // Match the window's aspect ratio so fitting the canvas height never leaves
        // horizontal letterboxing, including when larger batches make the canvas taller.
        var canvasHeight = (DataContext as BatchAwardViewModel)?.CanvasHeight ?? 1080;
        PageCanvas.Width = canvasHeight * Bounds.Width / Bounds.Height;
    }

    private void UpdateColumnWidths()
    {
        var nameRatio = (DataContext as BatchAwardViewModel)?.NameWidthRatio ?? 0.5;
        var sideRatio = (1 - nameRatio) / 2;
        ContentColumns.ColumnDefinitions[0].Width = new GridLength(sideRatio, GridUnitType.Star);
        ContentColumns.ColumnDefinitions[1].Width = new GridLength(nameRatio, GridUnitType.Star);
        ContentColumns.ColumnDefinitions[2].Width = new GridLength(sideRatio, GridUnitType.Star);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToVisualTree = true;
        UpdateNameScrolling();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToVisualTree = false;
        ResetNameScrolling();
    }

    private void UpdateNameScrolling()
    {
        if (!_isAttachedToVisualTree || !IsEffectivelyVisible || DataContext is not BatchAwardViewModel batchAward)
        {
            ResetNameScrolling();
            return;
        }

        var contentHeight = BatchNames.Bounds.Height;
        var viewportHeight = NamesViewport.Bounds.Height;
        if (contentHeight <= 0 || viewportHeight <= 0)
        {
            ResetNameScrolling();
            return;
        }

        if (contentHeight <= viewportHeight + 0.5)
        {
            ResetNameScrolling();
            NamesStrip.VerticalAlignment = VerticalAlignment.Center;
            return;
        }

        NamesStrip.VerticalAlignment = VerticalAlignment.Top;
        RepeatedBatchNames.IsVisible = true;
        if (Math.Abs(_nameLoopHeight - contentHeight) <= 0.5)
            return;

        StopNameAnimation();
        _nameLoopHeight = contentHeight;
        var version = _scrollVersion;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ =>
        {
            if (version != _scrollVersion || !IsEffectivelyVisible || !ReferenceEquals(DataContext, batchAward) ||
                ElementComposition.GetElementVisual(NamesStrip) is not { } visual)
                return;

            _nameVisual = visual;
            var cycle = TimeSpan.FromSeconds(batchAward.NameScrollCycleSeconds);
            var origin = new Vector3D(NamesStrip.Bounds.X, NamesStrip.Bounds.Y, 0);
            var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
            animation.Duration = cycle;
            animation.DelayTime = NameScrollStartDelay;
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            animation.IterationBehavior = AnimationIterationBehavior.Forever;
            animation.InsertKeyFrame(0, origin);
            animation.InsertKeyFrame(1, origin - new Vector3D(0, _nameLoopHeight, 0), new LinearEasing());
            visual.StartAnimation(nameof(CompositionVisual.Offset), animation);
        });
    }

    private void StopNameAnimation()
    {
        _scrollVersion++;
        if (_nameVisual is not { } visual)
            return;

        var reset = visual.Compositor.CreateVector3DKeyFrameAnimation();
        reset.Duration = TimeSpan.FromMilliseconds(1);
        reset.InsertKeyFrame(1, visual.Offset);
        visual.StartAnimation(nameof(CompositionVisual.Offset), reset);
        _nameVisual = null;
    }

    private void ResetNameScrolling()
    {
        if (_nameLoopHeight > 0)
            StopNameAnimation();
        _nameLoopHeight = 0;
        RepeatedBatchNames.IsVisible = false;
    }
}
