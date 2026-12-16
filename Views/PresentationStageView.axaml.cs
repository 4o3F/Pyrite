using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Pyrite.Services;
using Pyrite.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;

namespace Pyrite.Views;

public partial class PresentationStageView : UserControl
{
    private const double FocusAnchorRatio = 2.0 / 3.0;
    private const double ScrollEpsilon = 0.5;
    private const double IntroTopPauseSeconds = 1;
    private static readonly TimeSpan FocusScrollDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan AwardOverlayFadeDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan BatchAwardFadeDuration = TimeSpan.FromMilliseconds(350);
    private static readonly CubicEaseOut ScrollEasing = new();
    private static readonly CubicEaseInOut FadeEasing = new();
    private static readonly LinearEasing FlyEasing = new();

    private INotifyPropertyChanged? _subscribedViewModel;
    private CompositionVisual? _focusPresenter;
    private ScrollViewer? _focusScrollViewer;
    private IDisposable? _focusScrollTimer;
    private Vector _focusOffset;
    private DispatcherTimer? _awardOverlayFadeTimer;
    private DispatcherTimer? _batchAwardFadeTimer;
    private DispatcherTimer? _autoAdvanceTimer;
    private bool _introScrollActive;
    private double _introScrollElapsedSeconds;
    private ScrollViewer? _introScrollViewer;
    private PresentationStageViewModel? _introScrollViewModel;
    private long _introScrollStartTimestamp;
    private PresentationStageViewModel? _batchAdvanceAfterFade;
    private bool _anchorRequestQueued;
    private bool _deferredRetryQueued;
    private bool _isAttachedToVisualTree;
    private long _lastHandledMoveUpRequestId;
    private readonly List<ActiveMoveUpAnimation> _activeMoveUpAnimations = [];
    private readonly Stack<RecyclingContentPresenter> _moveUpPresenters = new();
    private readonly Dictionary<Control, CompositionVisual> _shiftingRows = [];

    public PresentationStageView()
    {
        InitializeComponent();
        KeyDown += OnKeyDown;
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        PointerPressed += OnPointerPressed;
        SizeChanged += OnViewSizeChanged;
        ScoreboardList.SizeChanged += (_, _) =>
        {
            SyncViewportToViewModel();
            RequestFocusedRowAnchor();
        };
        ScoreboardList.LayoutUpdated += (_, _) => TryStartIntroScroll();
        ScoreboardList.ContainerPrepared += OnContainerPrepared;
        ScoreboardList.ContainerClearing += OnContainerClearing;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F12)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.Space or Key.PageDown))
        {
            return;
        }

        HandleStepRequested();
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Focus();

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        HandleStepRequested();
        e.Handled = true;
    }

    private void HandleStepRequested()
    {
        if (DataContext is not PresentationStageViewModel vm || _batchAwardFadeTimer?.IsEnabled == true)
        {
            return;
        }

        if (vm.IsBatchAwardVisible)
        {
            // Keep the batch data and photos alive until the fade-out finishes.
            _batchAdvanceAfterFade = vm;
            StopAutoAdvanceTimer();
            AnimateBatchAwardOverlayVisibility(false);
            return;
        }

        AdvanceManualStep(vm);
    }

    private void AdvanceManualStep(PresentationStageViewModel vm)
    {
        if (vm.HandleManualStepRequested())
        {
            ResetAutoAdvanceTimer();
        }
        else
        {
            UpdateAutoAdvanceTimer();
        }
    }

    private void ToggleFullscreen()
    {
        if (TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        window.WindowState = window.WindowState == WindowState.FullScreen
            ? WindowState.Normal
            : WindowState.FullScreen;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToVisualTree = true;
        SetAwardOverlayVisibilityImmediate((DataContext as PresentationStageViewModel)?.IsAwardOverlayVisible ?? false);
        SetBatchAwardOverlayVisibilityImmediate((DataContext as PresentationStageViewModel)?.IsBatchAwardVisible ?? false);
        Focus();
        SyncViewportToViewModel();
        TryStartIntroScroll();
        RequestFocusedRowAnchor();
        ResetAutoAdvanceTimer();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToVisualTree = false;
        StopAutoAdvanceTimer();
        StopIntroScroll();
        DisableFocusScroll();
        StopAllMoveUpAnimations();
        StopAwardOverlayFadeAnimation();
        StopBatchAwardFadeAnimation();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        StopAutoAdvanceTimer();
        StopIntroScroll();
        DisableFocusScroll();
        StopAllMoveUpAnimations();
        _lastHandledMoveUpRequestId = 0;

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel = null;
        }

        _subscribedViewModel = DataContext as INotifyPropertyChanged;
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        if (DataContext is PresentationStageViewModel vm)
        {
            SetAwardOverlayVisibilityImmediate(vm.IsAwardOverlayVisible);
            SetBatchAwardOverlayVisibilityImmediate(vm.IsBatchAwardVisible);
        }
        else
        {
            SetAwardOverlayVisibilityImmediate(false);
            SetBatchAwardOverlayVisibilityImmediate(false);
        }

        SyncViewportToViewModel();
        TryStartIntroScroll();
        RequestFocusedRowAnchor();
        ResetAutoAdvanceTimer();
    }

    private void TryStartIntroScroll()
    {
        if (!_isAttachedToVisualTree || _introScrollActive ||
            DataContext is not PresentationStageViewModel vm || !vm.IsStarted ||
            vm.StartupPhase != PresentationStartupPhase.BrowsingFrozenScoreboard)
            return;

        var scrollViewer = ScoreboardList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var topLevel = TopLevel.GetTopLevel(this);
        if (scrollViewer is null || scrollViewer.Viewport.Height <= 0 || topLevel is null)
            return;

        DisableFocusScroll();
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, 0);
        _introScrollViewer = scrollViewer;
        _introScrollViewModel = vm;
        _introScrollStartTimestamp = Stopwatch.GetTimestamp();
        _introScrollElapsedSeconds = 0;
        _introScrollActive = true;
        // The intro still advances the virtualized viewport on UI frames.
        topLevel.RequestAnimationFrame(OnIntroScrollFrame);
    }

    private void OnIntroScrollFrame(TimeSpan _)
    {
        if (!_introScrollActive)
            return;

        var vm = _introScrollViewModel;
        var scrollViewer = _introScrollViewer;
        if (!_isAttachedToVisualTree || vm is null || scrollViewer is null || !vm.IsStarted ||
            !ReferenceEquals(DataContext, vm) || vm.StartupPhase != PresentationStartupPhase.BrowsingFrozenScoreboard)
        {
            StopIntroScroll();
            return;
        }

        var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(_introScrollStartTimestamp).TotalSeconds -
            IntroTopPauseSeconds, 0, vm.IntroScrollSeconds);
        var remainingSeconds = vm.IntroScrollSeconds - _introScrollElapsedSeconds;
        var frameProgress = remainingSeconds > 0
            ? Math.Clamp((elapsed - _introScrollElapsedSeconds) / remainingSeconds, 0, 1)
            : 1;
        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        // Virtualized rows can revise the estimated extent as they are measured. Advance
        // from the current offset instead of reprojecting the entire elapsed percentage,
        // which otherwise makes each extent correction appear as a sudden jump.
        var offset = scrollViewer.Offset.Y;
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X,
            Math.Clamp(offset + Math.Max(0, maxOffset - offset) * frameProgress, 0, maxOffset));
        _introScrollElapsedSeconds = elapsed;
        if (elapsed >= vm.IntroScrollSeconds)
        {
            vm.CompleteIntroScroll();
            StopIntroScroll();
        }
        else if (TopLevel.GetTopLevel(this) is { } topLevel)
            topLevel.RequestAnimationFrame(OnIntroScrollFrame);
        else
            StopIntroScroll();
    }

    private void StopIntroScroll()
    {
        _introScrollActive = false;
        _introScrollViewer = null;
        _introScrollViewModel = null;
    }

    private void OnViewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        SyncViewportToViewModel();
    }

    private void SyncViewportToViewModel()
    {
        if (DataContext is not PresentationStageViewModel vm)
        {
            return;
        }

        var scrollViewer = ScoreboardList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var viewportWidth = scrollViewer?.Viewport.Width ?? 0;
        var viewportHeight = scrollViewer?.Viewport.Height ?? 0;
        var totalHeight = scrollViewer?.Extent.Height ?? 0;

        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            viewportWidth = ScoreboardList.Bounds.Width;
            viewportHeight = ScoreboardList.Bounds.Height;
            totalHeight = Math.Max(totalHeight, ScoreboardList.Bounds.Height);
        }

        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            viewportWidth = Bounds.Width;
            viewportHeight = Bounds.Height;
            totalHeight = Math.Max(totalHeight, Bounds.Height);
        }

        if (viewportWidth <= 0 || viewportHeight <= 0)
        {
            return;
        }

        vm.UpdateViewport(viewportWidth, viewportHeight, totalHeight);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PresentationStageViewModel.StartupPhase) or nameof(PresentationStageViewModel.IsStarted))
        {
            if (DataContext is PresentationStageViewModel { IsStarted: true,
                    StartupPhase: PresentationStartupPhase.BrowsingFrozenScoreboard })
                TryStartIntroScroll();
            else
                StopIntroScroll();
            if (DataContext is not PresentationStageViewModel { IsStarted: true })
            {
                DisableFocusScroll();
                StopAllMoveUpAnimations();
                StopAwardOverlayFadeAnimation();
                StopBatchAwardFadeAnimation();
                _anchorRequestQueued = false;
                _deferredRetryQueued = false;
            }
            ResetAutoAdvanceTimer();
        }

        if (e.PropertyName == nameof(PresentationStageViewModel.IsBatchAwardVisible))
        {
            var isVisible = (DataContext as PresentationStageViewModel)?.IsBatchAwardVisible ?? false;
            if (isVisible)
                AnimateBatchAwardOverlayVisibility(true);
            else
                SetBatchAwardOverlayVisibilityImmediate(false);

            UpdateAutoAdvanceTimer();
            return;
        }

        if (e.PropertyName == nameof(PresentationStageViewModel.IsAwardOverlayVisible))
        {
            var isVisible = (DataContext as PresentationStageViewModel)?.IsAwardOverlayVisible ?? false;
            AnimateAwardOverlayVisibility(isVisible);
            UpdateAutoAdvanceTimer();
            return;
        }

        if (e.PropertyName == nameof(PresentationStageViewModel.MoveUpAnimationRequest))
        {
            HandleMoveUpAnimationRequest();
            return;
        }

        if (e.PropertyName == nameof(PresentationStageViewModel.CurrentAutoAdvanceIntervalSeconds))
        {
            ResetAutoAdvanceTimer();
        }
        else if (e.PropertyName == nameof(PresentationStageViewModel.CanAutoAdvance))
        {
            UpdateAutoAdvanceTimer();
        }

        if (!string.IsNullOrEmpty(e.PropertyName) &&
            e.PropertyName != nameof(PresentationStageViewModel.FocusedRowIndex))
        {
            return;
        }

        var focusedRowIndex = (DataContext as PresentationStageViewModel)?.FocusedRowIndex ?? -1;
        if (focusedRowIndex < 0)
        {
            return;
        }

        RequestFocusedRowAnchor();
    }

    private void UpdateAutoAdvanceTimer()
    {
        if (DataContext is not PresentationStageViewModel vm || !CanRunAutoAdvance(vm))
        {
            StopAutoAdvanceTimer();
            return;
        }

        StartAutoAdvanceTimer(vm);
    }

    private void ResetAutoAdvanceTimer()
    {
        StopAutoAdvanceTimer();
        if (DataContext is PresentationStageViewModel vm && CanRunAutoAdvance(vm))
        {
            StartAutoAdvanceTimer(vm);
        }
    }

    private void StartAutoAdvanceTimer(PresentationStageViewModel vm)
    {
        if (_autoAdvanceTimer is null)
        {
            _autoAdvanceTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(vm.CurrentAutoAdvanceIntervalSeconds),
                DispatcherPriority.Background,
                OnAutoAdvanceTick);
        }

        _autoAdvanceTimer.Interval = TimeSpan.FromSeconds(vm.CurrentAutoAdvanceIntervalSeconds);
        if (!_autoAdvanceTimer.IsEnabled)
        {
            _autoAdvanceTimer.Start();
        }
    }

    private void StopAutoAdvanceTimer()
    {
        _autoAdvanceTimer?.Stop();
    }

    private void OnAutoAdvanceTick(object? sender, EventArgs e)
    {
        if (DataContext is not PresentationStageViewModel vm || !CanRunAutoAdvance(vm))
        {
            StopAutoAdvanceTimer();
            return;
        }

        // Like repeated manual steps, ordinary automatic steps do not wait for
        // scrolling or row movement. Those animations retain their own durations.
        if (vm.HandleAutoStepRequested())
        {
            ResetAutoAdvanceTimer();
            return;
        }

        StopAutoAdvanceTimer();
    }

    private bool CanRunAutoAdvance(PresentationStageViewModel vm)
    {
        return _isAttachedToVisualTree && vm.CanAutoAdvance &&
               _awardOverlayFadeTimer?.IsEnabled != true && _batchAwardFadeTimer?.IsEnabled != true;
    }

    private void HandleMoveUpAnimationRequest()
    {
        Trace.WriteLine("[MoveUpAnim] Property changed for MoveUpAnimationRequest.");
        if (DataContext is not PresentationStageViewModel vm ||
            vm.MoveUpAnimationRequest is null)
        {
            Trace.WriteLine("[MoveUpAnim] Skip request: VM/request is null.");
            return;
        }

        var request = vm.MoveUpAnimationRequest;
        if (request.RequestId <= _lastHandledMoveUpRequestId)
        {
            Trace.WriteLine($"[MoveUpAnim] Skip request: stale id={request.RequestId}, last={_lastHandledMoveUpRequestId}.");
            return;
        }

        _lastHandledMoveUpRequestId = request.RequestId;
        // The collection has moved, but realized containers still have their previous bounds.
        PrepareDownShifts(request, TimeSpan.FromSeconds(vm.ScrollAnimationSeconds));
        Trace.WriteLine($"[MoveUpAnim] Accept request: id={request.RequestId}, team={request.TeamId}, from={request.FromIndex}, to={request.ToIndex}.");
        Dispatcher.UIThread.Post(
            () => TryStartMoveUpAnimation(request, allowDeferredRetry: true),
            DispatcherPriority.Render);
    }

    private void RequestFocusedRowAnchor()
    {
        if (_anchorRequestQueued || DataContext is not PresentationStageViewModel vm ||
            !vm.IsStarted || vm.StartupPhase == PresentationStartupPhase.BrowsingFrozenScoreboard)
        {
            return;
        }

        _anchorRequestQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _anchorRequestQueued = false;
            TryAnchorFocusedRow(allowDeferredRetry: true);
        }, DispatcherPriority.Render);
    }

    private void TryAnchorFocusedRow(bool allowDeferredRetry)
    {
        if (DataContext is not PresentationStageViewModel vm || !vm.IsStarted ||
            vm.StartupPhase == PresentationStartupPhase.BrowsingFrozenScoreboard)
        {
            return;
        }

        var focusedIndex = vm.FocusedRowIndex;
        if (focusedIndex < 0 || focusedIndex >= ScoreboardList.ItemCount)
        {
            return;
        }

        var scrollViewer = ScoreboardList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scrollViewer is null)
        {
            return;
        }

        var viewportHeight = scrollViewer.Viewport.Height;
        var extentHeight = scrollViewer.Extent.Height;
        if (viewportHeight <= 0 || extentHeight <= 0)
        {
            return;
        }

        var itemContainer = ScoreboardList.ContainerFromIndex(focusedIndex) as Control;
        if (itemContainer is null)
        {
            if (allowDeferredRetry && !_deferredRetryQueued)
            {
                _deferredRetryQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _deferredRetryQueued = false;
                    TryAnchorFocusedRow(allowDeferredRetry: false);
                }, DispatcherPriority.Loaded);
            }

            return;
        }

        var itemTop = itemContainer.TranslatePoint(new Point(0, 0), scrollViewer);
        if (!itemTop.HasValue)
        {
            return;
        }

        var targetYInViewport = viewportHeight * FocusAnchorRatio;
        var currentOffsetY = scrollViewer.Offset.Y;
        var delta = itemTop.Value.Y - targetYInViewport;
        var maxOffsetY = Math.Max(0, extentHeight - viewportHeight);
        var targetOffsetY = Math.Clamp(currentOffsetY + delta, 0, maxOffsetY);

        if (Math.Abs(targetOffsetY - currentOffsetY) <= ScrollEpsilon)
        {
            return;
        }

        var travel = targetOffsetY - currentOffsetY;
        var canGlide = _focusPresenter is null && CanGlideTo(targetOffsetY, travel, viewportHeight);
        DisableFocusScroll();

        _focusScrollViewer = scrollViewer;
        _focusScrollViewer.PropertyChanged += OnFocusScrollChanged;
        if (canGlide && ScoreboardList.Presenter is { } presenter &&
            ElementComposition.GetElementVisual(presenter) is { } visual)
        {
            _focusPresenter = visual;
            visual.ImplicitAnimations = CreateOffsetAnimations(visual, FocusScrollDuration, ScrollEasing);
            _focusScrollTimer = DispatcherTimer.RunOnce(DisableFocusScroll, FocusScrollDuration, DispatcherPriority.Render);
            SetOffset(targetOffsetY);
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        _focusScrollTimer = DispatcherTimer.Run(() =>
        {
            var progress = Stopwatch.GetElapsedTime(startedAt) / FocusScrollDuration;
            if (progress < 1)
            {
                SetOffset(currentOffsetY + travel * ScrollEasing.Ease(progress));
                return true;
            }

            SetOffset(targetOffsetY);
            DisableFocusScroll();
            return false;
        }, TimeSpan.FromMilliseconds(16), DispatcherPriority.Render);

        void SetOffset(double y)
        {
            _focusOffset = new Vector(scrollViewer.Offset.X, y);
            scrollViewer.Offset = _focusOffset;
        }
    }

    private bool CanGlideTo(double targetOffsetY, double travel, double viewportHeight)
    {
        if (ScoreboardList.ItemsPanelRoot is not VirtualizingStackPanel panel ||
            Math.Abs(travel) + 1 > viewportHeight * panel.CacheLength)
            return false;

        var edgeIndex = travel < 0 ? panel.FirstRealizedIndex : panel.LastRealizedIndex;
        if (edgeIndex < 0 || ScoreboardList.ContainerFromIndex(edgeIndex) is not { } edge)
            return false;

        return travel < 0
            ? edge.Bounds.Top <= targetOffsetY + ScrollEpsilon
            : edge.Bounds.Bottom >= targetOffsetY + viewportHeight - ScrollEpsilon;
    }

    private void OnFocusScrollChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.OffsetProperty && _focusScrollViewer?.Offset != _focusOffset)
            DisableFocusScroll();
    }

    private void DisableFocusScroll()
    {
        _focusScrollTimer?.Dispose();
        _focusScrollTimer = null;
        if (_focusScrollViewer is not null)
            _focusScrollViewer.PropertyChanged -= OnFocusScrollChanged;
        _focusScrollViewer = null;
        if (_focusPresenter is not null)
            _focusPresenter.ImplicitAnimations = null;
        _focusPresenter = null;
    }

    private static ImplicitAnimationCollection CreateOffsetAnimations(
        CompositionVisual visual, TimeSpan duration, Easing easing, Vector3D? start = null)
    {
        var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.Target = nameof(CompositionVisual.Offset);
        animation.Duration = duration;
        if (start is { } origin)
            animation.InsertKeyFrame(0, origin);
        animation.InsertExpressionKeyFrame(1, "this.FinalValue", easing);
        var animations = visual.Compositor.CreateImplicitAnimationCollection();
        animations[animation.Target] = animation;
        return animations;
    }

    private void PrepareDownShifts(MoveUpAnimationRequest request, TimeSpan duration)
    {
        ImplicitAnimationCollection? animations = null;
        var shifted = new List<Control>();
        foreach (var row in ScoreboardList.GetRealizedContainers())
        {
            if (row.DataContext is not PreFreezeScoreboardRowViewModel team)
                continue;
            if (team.TeamId == request.TeamId)
            {
                // A row still shifting from a previous move must now follow its ghost.
                if (_shiftingRows.Remove(row, out var previous))
                    CancelDownShift(previous);
                continue;
            }

            var index = ScoreboardList.IndexFromContainer(row);
            if (index <= request.ToIndex || index > request.FromIndex ||
                ElementComposition.GetElementVisual(row) is not { } visual)
                continue;

            animations ??= CreateOffsetAnimations(visual, duration, ScrollEasing);
            visual.ImplicitAnimations = animations;
            _shiftingRows[row] = visual;
            shifted.Add(row);
        }

        if (shifted.Count == 0)
            return;

        DispatcherTimer.RunOnce(() =>
        {
            foreach (var row in shifted)
            {
                // A later resort may already have started another shift on this row.
                if (_shiftingRows.TryGetValue(row, out var visual) && ReferenceEquals(visual.ImplicitAnimations, animations))
                {
                    visual.ImplicitAnimations = null;
                    _shiftingRows.Remove(row);
                }
            }
        }, duration, DispatcherPriority.Render);
    }

    private void OnContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container.DataContext is not PreFreezeScoreboardRowViewModel team)
            return;

        foreach (var flight in _activeMoveUpAnimations)
        {
            if (flight.TeamId == team.TeamId)
                flight.HideRow(e.Container);
        }
    }

    private void OnContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (_shiftingRows.Remove(e.Container, out var visual))
            CancelDownShift(visual);

        foreach (var flight in _activeMoveUpAnimations)
        {
            if (!ReferenceEquals(flight.HiddenRow, e.Container))
                continue;
            e.Container.Opacity = 1;
            flight.HiddenRow = null;
        }
    }

    private static void CancelDownShift(CompositionVisual visual)
    {
        visual.ImplicitAnimations = null;
        // A reused container can have the same target bounds, so force the previous shift to finish.
        var reset = visual.Compositor.CreateVector3DKeyFrameAnimation();
        reset.Duration = TimeSpan.FromMilliseconds(1);
        reset.InsertKeyFrame(1, visual.Offset);
        visual.StartAnimation(nameof(CompositionVisual.Offset), reset);
    }

    private void TryStartMoveUpAnimation(MoveUpAnimationRequest request, bool allowDeferredRetry)
    {
        Trace.WriteLine($"[MoveUpAnim] TryStart: id={request.RequestId}, team={request.TeamId}, from={request.FromIndex}, to={request.ToIndex}, retry={allowDeferredRetry}.");
        if (DataContext is not PresentationStageViewModel vm || !vm.IsStarted ||
            vm.StartupPhase == PresentationStartupPhase.BrowsingFrozenScoreboard)
        {
            Trace.WriteLine("[MoveUpAnim] Abort: presentation is not resolving rows.");
            return;
        }

        var teamIndex = -1;
        for (var i = 0; i < vm.PreFreezeRows.Count; i++)
        {
            if (string.Equals(vm.PreFreezeRows[i].TeamId, request.TeamId, StringComparison.Ordinal))
            {
                teamIndex = i;
                break;
            }
        }

        if (teamIndex < 0 || teamIndex >= ScoreboardList.ItemCount)
        {
            Trace.WriteLine($"[MoveUpAnim] Abort: invalid teamIndex={teamIndex}, itemCount={ScoreboardList.ItemCount}.");
            return;
        }

        var scrollViewer = ScoreboardList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scrollViewer is null)
        {
            Trace.WriteLine("[MoveUpAnim] Abort: ScrollViewer not found.");
            return;
        }

        var viewportTopInOverlay = scrollViewer.TranslatePoint(new Point(0, 0), MoveUpOverlay);
        if (!viewportTopInOverlay.HasValue || scrollViewer.Viewport.Height <= 0)
        {
            Trace.WriteLine($"[MoveUpAnim] Abort: invalid viewport transform/size. hasTop={viewportTopInOverlay.HasValue}, viewportH={scrollViewer.Viewport.Height:F2}.");
            return;
        }

        var rowDelta = request.FromIndex - request.ToIndex;
        if (rowDelta <= 0)
        {
            Trace.WriteLine($"[MoveUpAnim] Abort: non-upward rowDelta={rowDelta}.");
            return;
        }

        var teamContainer = ScoreboardList.ContainerFromIndex(teamIndex) as Control;
        var fromContainer = request.FromIndex >= 0 && request.FromIndex < ScoreboardList.ItemCount
            ? ScoreboardList.ContainerFromIndex(request.FromIndex) as Control
            : null;

        if (teamContainer is null && fromContainer is null && allowDeferredRetry)
        {
            Trace.WriteLine("[MoveUpAnim] Defer once: both destination and source containers unrealized.");
            Dispatcher.UIThread.Post(
                () => TryStartMoveUpAnimation(request, allowDeferredRetry: false),
                DispatcherPriority.Loaded);
            return;
        }

        var metricContainer = fromContainer ?? teamContainer;
        var rowHeight = metricContainer?.Bounds.Height ?? 0;
        var rowWidth = metricContainer?.Bounds.Width ?? 0;
        if (rowHeight <= 0 || rowWidth <= 0)
        {
            Trace.WriteLine($"[MoveUpAnim] Metric fallback: invalid row size w={rowWidth:F2}, h={rowHeight:F2}; using defaults.");
            rowHeight = 62;
            rowWidth = Math.Max(1, scrollViewer.Viewport.Width);
        }

        var destinationVisible = false;
        var destinationY = viewportTopInOverlay.Value.Y;
        var destinationX = viewportTopInOverlay.Value.X;
        if (teamContainer is not null)
        {
            var rowTopInOverlay = teamContainer.TranslatePoint(new Point(0, 0), MoveUpOverlay);
            var rowTopInViewport = teamContainer.TranslatePoint(new Point(0, 0), scrollViewer);
            if (rowTopInOverlay.HasValue && rowTopInViewport.HasValue)
            {
                destinationY = rowTopInOverlay.Value.Y;
                destinationX = rowTopInOverlay.Value.X;
                destinationVisible =
                    rowTopInViewport.Value.Y < scrollViewer.Viewport.Height &&
                    rowTopInViewport.Value.Y + rowHeight > 0;
            }
            else
            {
                Trace.WriteLine("[MoveUpAnim] Destination container exists but transform failed.");
            }
        }
        else
        {
            Trace.WriteLine("[MoveUpAnim] Destination container is null (likely offscreen/unrealized).");
        }

        var startY = destinationY + (rowDelta * rowHeight);
        if (fromContainer is not null)
        {
            var fromTopInOverlay = fromContainer.TranslatePoint(new Point(0, 0), MoveUpOverlay);
            if (fromTopInOverlay.HasValue)
            {
                startY = fromTopInOverlay.Value.Y;
                destinationX = fromTopInOverlay.Value.X;
            }
            else
            {
                Trace.WriteLine("[MoveUpAnim] Source container exists but transform failed.");
            }
        }
        else
        {
            Trace.WriteLine("[MoveUpAnim] Source container is null (fallback startY from delta).");
        }

        var effectiveTargetY = destinationVisible ? destinationY : viewportTopInOverlay.Value.Y;
        var visualTargetY = destinationVisible ? destinationY : (effectiveTargetY - rowHeight);
        var effectiveDistance = Math.Abs(effectiveTargetY - startY);
        var rowFlyDurationSeconds = vm.RowFlyAnimationSeconds;
        var duration = TimeSpan.FromSeconds(rowFlyDurationSeconds);
        var durationMs = rowFlyDurationSeconds * 1000.0;
        var derivedSpeed = effectiveDistance / rowFlyDurationSeconds;
        Trace.WriteLine(
            $"[MoveUpAnim] Geometry: startY={startY:F2}, destinationY={destinationY:F2}, edgeY={viewportTopInOverlay.Value.Y:F2}, " +
            $"destinationVisible={destinationVisible}, edgeTargetY={effectiveTargetY:F2}, visualTargetY={visualTargetY:F2}, distance={effectiveDistance:F2}, durationMs={durationMs:F2}, speed={derivedSpeed:F2}px/s, " +
            $"rowW={rowWidth:F2}, rowH={rowHeight:F2}.");

        RenderTargetBitmap? snapshot = null;
        if (teamContainer is { Opacity: > 0 })
        {
            snapshot = CreateRowSnapshot(teamContainer, rowWidth, rowHeight);
            Trace.WriteLine($"[MoveUpAnim] Snapshot from live container success={snapshot is not null}.");
        }

        Control overlayVisual;
        if (snapshot is not null)
        {
            var overlayImage = new Image
            {
                Source = snapshot,
                Width = rowWidth,
                Height = rowHeight,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false
            };
            overlayVisual = overlayImage;
            Trace.WriteLine("[MoveUpAnim] Overlay visual uses live-container bitmap snapshot.");
        }
        else if (teamIndex >= 0 && teamIndex < vm.PreFreezeRows.Count)
        {
            var presenter = CreateMoveUpOverlayPresenter(vm.PreFreezeRows[teamIndex], rowWidth, rowHeight, out _);
            if (presenter is null)
            {
                Trace.WriteLine("[MoveUpAnim] Abort: failed to create data-template overlay presenter.");
                return;
            }

            overlayVisual = presenter;
        }
        else
        {
            Trace.WriteLine("[MoveUpAnim] Abort: cannot create any overlay visual.");
            return;
        }

        // Transparent cells in a snapshot should not expose the text of the row underneath.
        var ghost = new Border
        {
            Background = ScoreboardList.Background,
            Child = overlayVisual,
            ZIndex = 2000,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ghost, destinationX);
        Canvas.SetTop(ghost, startY);

        var flight = new ActiveMoveUpAnimation(ghost, snapshot, request.TeamId);
        if (teamContainer is not null)
            flight.HideRow(teamContainer);
        _activeMoveUpAnimations.Add(flight);

        // Commit the start position before allowing Offset changes to animate.
        ghost.Loaded += (_, _) =>
        {
            TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ =>
            {
                if (!_activeMoveUpAnimations.Contains(flight))
                    return;

                if (ElementComposition.GetElementVisual(ghost) is { } visual)
                {
                    visual.ImplicitAnimations = CreateOffsetAnimations(visual, duration, FlyEasing,
                        new Vector3D(destinationX, startY, 0));
                }
                Canvas.SetTop(ghost, visualTargetY);
                flight.Completion = DispatcherTimer.RunOnce(
                    () => CompleteMoveUpAnimation(flight), duration, DispatcherPriority.Render);
            });
        };
        MoveUpOverlay.Children.Add(ghost);
    }

    private void StopAllMoveUpAnimations()
    {
        while (_activeMoveUpAnimations.Count > 0)
            CompleteMoveUpAnimation(_activeMoveUpAnimations[^1]);
        _moveUpPresenters.Clear();

        foreach (var visual in _shiftingRows.Values)
            CancelDownShift(visual);
        _shiftingRows.Clear();
    }

    private void CompleteMoveUpAnimation(ActiveMoveUpAnimation flight)
    {
        flight.Completion?.Dispose();
        _activeMoveUpAnimations.Remove(flight);
        MoveUpOverlay.Children.Remove(flight.OverlayVisual);
        if (flight.OverlayVisual.Child is RecyclingContentPresenter presenter)
        {
            flight.OverlayVisual.Child = null;
            presenter.Item = null;
            _moveUpPresenters.Push(presenter);
        }
        if (flight.HiddenRow is { } row && !_activeMoveUpAnimations.Any(other => ReferenceEquals(other.HiddenRow, row)))
            row.Opacity = 1;
        flight.Snapshot?.Dispose();
    }

    private static DispatcherTimer FadeOverlay(Control overlay, bool visible, TimeSpan duration,
        Action onCompleted)
    {
        var startOpacity = overlay.Opacity;
        var targetOpacity = visible ? 1.0 : 0.0;
        var startedAt = Stopwatch.GetTimestamp();
        if (visible)
            overlay.IsVisible = true;

        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            var progress = Stopwatch.GetElapsedTime(startedAt) / duration;
            if (progress < 1)
            {
                overlay.Opacity = startOpacity + (targetOpacity - startOpacity) * FadeEasing.Ease(progress);
                return;
            }

            overlay.Opacity = targetOpacity;
            overlay.IsVisible = visible;
            timer.Stop();
            onCompleted();
        };
        timer.Start();
        return timer;
    }

    private void AnimateAwardOverlayVisibility(bool visible)
    {
        StopAwardOverlayFadeAnimation();
        _awardOverlayFadeTimer = FadeOverlay(AwardOverlayRoot, visible, AwardOverlayFadeDuration,
            ResetAutoAdvanceTimer);
    }

    private void StopAwardOverlayFadeAnimation()
    {
        _awardOverlayFadeTimer?.Stop();
    }

    private void SetAwardOverlayVisibilityImmediate(bool visible)
    {
        StopAwardOverlayFadeAnimation();
        AwardOverlayRoot.IsVisible = visible;
        AwardOverlayRoot.Opacity = visible ? 1 : 0;
    }

    private void AnimateBatchAwardOverlayVisibility(bool visible)
    {
        _batchAwardFadeTimer?.Stop();
        if (visible)
            _batchAdvanceAfterFade = null;

        _batchAwardFadeTimer = FadeOverlay(BatchAwardOverlayRoot, visible, BatchAwardFadeDuration,
            CompleteBatchAwardFade);
    }

    private void CompleteBatchAwardFade()
    {
        var advanceAfterFade = _batchAdvanceAfterFade;
        StopBatchAwardFadeAnimation();

        // Only the session that requested dismissal may continue, and only after it is hidden.
        if (_isAttachedToVisualTree && advanceAfterFade is not null &&
            ReferenceEquals(DataContext, advanceAfterFade) && advanceAfterFade.IsBatchAwardVisible)
            AdvanceManualStep(advanceAfterFade);
        else
            ResetAutoAdvanceTimer();
    }

    private void StopBatchAwardFadeAnimation()
    {
        _batchAwardFadeTimer?.Stop();
        _batchAdvanceAfterFade = null;
    }

    private void SetBatchAwardOverlayVisibilityImmediate(bool visible)
    {
        StopBatchAwardFadeAnimation();
        BatchAwardOverlayRoot.IsVisible = visible;
        BatchAwardOverlayRoot.Opacity = visible ? 1 : 0;
    }

    private static RenderTargetBitmap? CreateRowSnapshot(Control source, double rowWidth, double rowHeight)
    {
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(rowWidth));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(rowHeight));
        var bitmap = new RenderTargetBitmap(new PixelSize(pixelWidth, pixelHeight));
        try
        {
            bitmap.Render(source);
            return bitmap;
        }
        catch
        {
            Trace.WriteLine("[MoveUpAnim] CreateRowSnapshot failed during bitmap.Render.");
            bitmap.Dispose();
            return null;
        }
    }

    private RecyclingContentPresenter? CreateMoveUpOverlayPresenter(
        PreFreezeScoreboardRowViewModel rowData,
        double rowWidth,
        double rowHeight,
        out bool reused)
    {
        reused = false;
        if (ScoreboardList.ItemTemplate is not { } template)
        {
            return null;
        }

        reused = _moveUpPresenters.TryPop(out var presenter);
        presenter ??= new RecyclingContentPresenter { IsHitTestVisible = false };
        presenter.Item = rowData;
        presenter.ItemTemplate = template;
        presenter.Width = rowWidth;
        presenter.Height = rowHeight;
        Trace.WriteLine($"[MoveUpAnim] Overlay visual uses live data-template presenter fallback. Reused={reused}.");
        presenter.Measure(new Size(rowWidth, rowHeight));
        presenter.Arrange(new Rect(0, 0, rowWidth, rowHeight));
        presenter.UpdateLayout();

        return presenter;
    }

    private sealed class ActiveMoveUpAnimation(Border overlayVisual, RenderTargetBitmap? snapshot, string teamId)
    {
        public Border OverlayVisual { get; } = overlayVisual;
        public RenderTargetBitmap? Snapshot { get; } = snapshot;
        public string TeamId { get; } = teamId;
        public Control? HiddenRow { get; set; }
        public IDisposable? Completion { get; set; }

        public void HideRow(Control row)
        {
            row.Opacity = 0;
            HiddenRow = row;
        }
    }
}
