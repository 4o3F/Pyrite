using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using Pyrite.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pyrite.ViewModels;

public sealed class PresentationStageViewModel : ViewModelBase, IDisposable
{
    private const int AwardBackgroundDecodeFallbackWidth = 1920;
    private const int AwardBackgroundDecodeMinWidth = 1280;
    private const int AwardBackgroundDecodeMaxWidth = 2560;
    private const double AwardBackgroundDecodeViewportScale = 1.2;
    private const int ScoreboardLogoDecodeWidth = 96;
    private const int AwardAffiliationLogoDecodeWidth = 256;
    private const int BatchTeamPhotoDecodeWidth = 384;
    private const int IndividualAwardLookahead = 3;
    private const int BatchPhotoLookahead = 16;
    private const int MaxLogoCacheItems = 512;
    private const long MaxLogoCacheApproxBytes = 64L * 1024 * 1024;

    private static readonly HashSet<string> MedalAwardIds = new(StringComparer.Ordinal)
    {
        "medal-gold", "medal-silver", "medal-bronze",
        "gold-medal", "silver-medal", "bronze-medal"
    };

    private ContestState? _contestState;
    private readonly BoundedBitmapCache _logoCache = new(MaxLogoCacheItems, MaxLogoCacheApproxBytes);
    private readonly AwardImagePreloader _awardImages = new();
    private readonly List<TeamStatus> _upcomingAwards = [];
    private Bitmap? _awardAffiliationLogoImage;
    private Bitmap? _awardBackgroundImage;
    private string _awardTeamName = string.Empty;
    private string _awardText = string.Empty;
    private string? _dataPath;
    private int _focusedRowIndex = -1;
    private bool _isAwardOverlayVisible;
    private bool _isInitialized;
    private bool _isStarted;
    private bool _isAutoAdvanceBatchActive;
    private PresentationStartupPhase _startupPhase;
    private int _lastMedalRowIndex = -1;
    private BatchAwardViewModel? _batchAward;
    private readonly List<string> _currentBatchTeamIds = [];
    private readonly Dictionary<string, string> _medalByTeamId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _batchSizeByGroup = new(StringComparer.Ordinal);
    private readonly HashSet<string> _batchTeamIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _topThreeRanks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _medalBatchEndTeamIds = new(StringComparer.Ordinal);
    private PyriteConfig _loadedConfig = PyriteConfig.Default();
    private readonly Dictionary<string, Queue<string>> _pendingRevealsByTeamId = new(StringComparer.Ordinal);
    private readonly List<ProblemDisplayInfo> _orderedProblems = [];
    private string? _pendingResortSolvedTeamId;
    private MoveUpAnimationRequest? _moveUpAnimationRequest;
    private long _moveUpAnimationRequestCounter;
    private PresentationRowState _state = PresentationRowState.RowInProgress;
    private double _viewportHeight;
    private double _viewportWidth;

    public PresentationStageViewModel()
    {
        ExitCommand = new RelayCommand(RequestExit);
        RevealCommand = new RelayCommand(() => RunReveal(), CanReveal);
        MoveUpCommand = new RelayCommand(() => RunMoveUp(), CanMoveUp);
        RefreshSessionStatus();
    }

    public event Action? ExitRequested;

    public RelayCommand ExitCommand { get; }
    public RelayCommand RevealCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public ObservableCollection<PreFreezeScoreboardRowViewModel> PreFreezeRows { get; } = [];
    public MoveUpAnimationRequest? MoveUpAnimationRequest
    {
        get => _moveUpAnimationRequest;
        private set => SetProperty(ref _moveUpAnimationRequest, value);
    }
    public bool AutoAdvanceEnabled => _loadedConfig.Presentation.AutoAdvanceEnabled;
    private bool IsBatchAwardPageEnabled => _loadedConfig.Presentation.BatchAwardEnabled && _batchTeamIds.Count > 0;
    private bool IsAutoAdvanceBatchEnabled => AutoAdvanceEnabled && IsBatchAwardPageEnabled;
    public PresentationStartupPhase StartupPhase
    {
        get => _startupPhase;
        private set
        {
            if (SetProperty(ref _startupPhase, value))
            {
                RevealCommand.NotifyCanExecuteChanged();
                MoveUpCommand.NotifyCanExecuteChanged();
                RefreshSessionStatus();
            }
        }
    }
    public double IntroScrollSeconds => float.IsFinite(_loadedConfig.Presentation.IntroScrollSeconds)
        ? Math.Clamp(_loadedConfig.Presentation.IntroScrollSeconds, 0.1, 3600)
        : 8;
    public bool CanAutoAdvance => IsInitialized && IsStarted && FocusedRowIndex >= 0 && !IsBatchAwardVisible &&
        (StartupPhase == PresentationStartupPhase.ResolvingBelowMedalBoundary ||
         (StartupPhase == PresentationStartupPhase.Normal && AutoAdvanceEnabled &&
          !(FocusedRowIndex == 0 && State == PresentationRowState.RowCompleteReadyToAdvance) &&
          (IsAutoAdvanceBatchEnabled ? IsAutoAdvanceBatchActive : State != PresentationRowState.RowCompleteAwardShowing)));
    public BatchAwardViewModel? BatchAward
    {
        get => _batchAward;
        private set
        {
            if (SetProperty(ref _batchAward, value))
            {
                OnPropertyChanged(nameof(IsBatchAwardVisible));
                OnPropertyChanged(nameof(CanAutoAdvance));
            }
        }
    }
    public bool IsBatchAwardVisible => BatchAward is not null;
    public bool IsAutoAdvanceBatchActive
    {
        get => _isAutoAdvanceBatchActive;
        private set
        {
            if (SetProperty(ref _isAutoAdvanceBatchActive, value))
                OnPropertyChanged(nameof(CanAutoAdvance));
        }
    }
    public double AutoAdvanceIntervalSeconds
    {
        get
        {
            var interval = _loadedConfig.Presentation.AutoAdvanceIntervalSeconds;
            return float.IsFinite(interval) ? Math.Clamp(interval, 0.1, 3600) : 1.0;
        }
    }
    public double AutoAdvanceAwardIntervalSeconds
    {
        get
        {
            var interval = _loadedConfig.Presentation.AutoAdvanceAwardIntervalSeconds;
            return float.IsFinite(interval) ? Math.Clamp(interval, 0.1, 3600) : 5.0;
        }
    }
    public double CurrentAutoAdvanceIntervalSeconds => State == PresentationRowState.RowCompleteAwardShowing
        ? AutoAdvanceAwardIntervalSeconds
        : AutoAdvanceIntervalSeconds;
    public double RowFlyAnimationSeconds => Math.Max(0.01, _loadedConfig.Presentation.RowFlyAnimationSeconds);
    public double ScrollAnimationSeconds => Math.Max(0.01, _loadedConfig.Presentation.ScrollAnimationSeconds);
    public bool IsAwardOverlayVisible
    {
        get => _isAwardOverlayVisible;
        private set => SetProperty(ref _isAwardOverlayVisible, value);
    }
    public Bitmap? AwardBackgroundImage => _awardBackgroundImage;
    public Bitmap? AwardAffiliationLogoImage
    {
        get => _awardAffiliationLogoImage;
        private set
        {
            var previous = _awardAffiliationLogoImage;
            if (SetProperty(ref _awardAffiliationLogoImage, value))
                previous?.Dispose();
        }
    }
    public string AwardTeamName
    {
        get => _awardTeamName;
        private set => SetProperty(ref _awardTeamName, value);
    }
    public string AwardText
    {
        get => _awardText;
        private set => SetProperty(ref _awardText, value);
    }

    public PresentationRowState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(CurrentAutoAdvanceIntervalSeconds));
                RefreshSessionStatus();
            }
        }
    }

    public int FocusedRowIndex
    {
        get => _focusedRowIndex;
        private set
        {
            if (SetProperty(ref _focusedRowIndex, value))
            {
                RefreshSessionStatus();
            }
        }
    }

    public bool IsInitialized
    {
        get => _isInitialized;
        private set
        {
            if (SetProperty(ref _isInitialized, value))
            {
                OnPropertyChanged(nameof(SessionStatus));
            }
        }
    }

    public bool IsStarted
    {
        get => _isStarted;
        private set
        {
            if (SetProperty(ref _isStarted, value))
            {
                OnPropertyChanged(nameof(SessionStatus));
            }
        }
    }

    public string SessionStatus =>
        $"Initialized={IsInitialized}, Started={IsStarted}, Startup={StartupPhase}, State={State}, FocusIndex={FocusedRowIndex}, " +
        $"Viewport={_viewportWidth:F0}x{_viewportHeight:F0}";

    public void Initialize(ContestState contestState, PyriteConfig config, string? dataPath)
    {
        ArgumentNullException.ThrowIfNull(contestState);
        ArgumentNullException.ThrowIfNull(config);

        Stop();
        _contestState = contestState;
        _loadedConfig = config;
        OnPropertyChanged(nameof(AutoAdvanceEnabled));
        OnPropertyChanged(nameof(IntroScrollSeconds));
        OnPropertyChanged(nameof(AutoAdvanceIntervalSeconds));
        OnPropertyChanged(nameof(AutoAdvanceAwardIntervalSeconds));
        OnPropertyChanged(nameof(CurrentAutoAdvanceIntervalSeconds));
        OnPropertyChanged(nameof(RowFlyAnimationSeconds));
        OnPropertyChanged(nameof(ScrollAnimationSeconds));
        HideAwardOverlay();
        _logoCache.Clear();
        _dataPath = dataPath;
        InitializePresentationRows(contestState);
        InitializeMedalBatchTracking(contestState);
        var presentedTeamIds = PreFreezeRows.Select(row => row.TeamId).ToHashSet(StringComparer.Ordinal);
        var finalRows = contestState.LeaderboardFinalized
            .Where(team => presentedTeamIds.Contains(team.TeamId))
            .ToList();
        _lastMedalRowIndex = finalRows.FindLastIndex(team => _medalByTeamId.ContainsKey(team.TeamId));
        _upcomingAwards.Clear();
        var firstRank = config.Presentation.SkipNoMedal ? _lastMedalRowIndex : finalRows.Count - 1;
        for (var i = firstRank; i >= 0; i--)
            if (HasAwards(finalRows[i].TeamId))
                _upcomingAwards.Add(finalRows[i]);
        _pendingResortSolvedTeamId = null;
        MoveUpAnimationRequest = null;
        // Leave the frozen rows untouched and unselected until the opening browse finishes.
        FocusedRowIndex = -1;
        State = PresentationRowState.RowInProgress;
        StartupPhase = PresentationStartupPhase.BrowsingFrozenScoreboard;
        IsInitialized = true;
        RevealCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        RefreshSessionStatus();
    }

    public void Start()
    {
        if (!IsInitialized)
        {
            return;
        }

        if (IsStarted)
            return;

        IsStarted = true;
        PreloadUpcomingAwards();
        RevealCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        RefreshSessionStatus();
    }

    public void CompleteIntroScroll()
    {
        if (!IsInitialized || !IsStarted || StartupPhase != PresentationStartupPhase.BrowsingFrozenScoreboard)
            return;

        FocusedRowIndex = _loadedConfig.Presentation.SkipNoMedal
            ? (_lastMedalRowIndex >= 0 ? PreFreezeRows.Count - 1 : -1)
            : FindInitialFocusedRowIndex();
        StartupPhase = _loadedConfig.Presentation.SkipNoMedal && FocusedRowIndex >= 0
            ? PresentationStartupPhase.ResolvingBelowMedalBoundary
            : PresentationStartupPhase.Normal;
        PauseAtMedalBoundary();
    }

    public void Stop()
    {
        _awardImages.Cancel();
        IsAutoAdvanceBatchActive = false;
        IsStarted = false;
        StartupPhase = PresentationStartupPhase.Inactive;
        ClearBatchAward();
        _currentBatchTeamIds.Clear();
        RevealCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        RefreshSessionStatus();
    }

    public void Dispose()
    {
        Stop();
        HideAwardOverlay();
        _upcomingAwards.Clear();
        PreFreezeRows.Clear();
        _logoCache.Clear();
        IsInitialized = false;
    }

    public void UpdateViewport(double width, double height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var previousDecodeWidth = CalculateAwardBackgroundDecodeWidth();
        _viewportWidth = width;
        _viewportHeight = height;
        if (IsStarted && previousDecodeWidth != CalculateAwardBackgroundDecodeWidth())
            PreloadUpcomingAwards();
        RefreshSessionStatus();
    }

    public void UpdateViewport(double width, double height, double totalHeight)
    {
        // Compatibility bridge: totalHeight is currently not used by VM logic.
        UpdateViewport(width, height);
    }

    public void HandleSpacePressed()
    {
        HandleManualStepRequested();
    }

    public bool HandleManualStepRequested()
    {
        if (!IsInitialized || !IsStarted ||
            StartupPhase is PresentationStartupPhase.Inactive or
                PresentationStartupPhase.BrowsingFrozenScoreboard or PresentationStartupPhase.ResolvingBelowMedalBoundary)
            return false;

        if (StartupPhase == PresentationStartupPhase.AwaitingMedalBoundary)
            StartupPhase = PresentationStartupPhase.Normal;

        if (IsBatchAwardVisible)
        {
            ClearBatchAward();
            _currentBatchTeamIds.Clear();
            // The final batch returns to the completed scoreboard without starting another batch.
            if (FocusedRowIndex == 0)
                return true;
        }

        if (IsAutoAdvanceBatchEnabled)
        {
            // Repeated clicks must not skip steps within a running batch.
            if (IsAutoAdvanceBatchActive ||
                (State == PresentationRowState.RowCompleteReadyToAdvance && FocusedRowIndex == 0))
                return false;

            IsAutoAdvanceBatchActive = true;
        }

        var advanced = TryAdvanceStep(autoTriggered: false);
        if (!advanced)
            IsAutoAdvanceBatchActive = false;
        return advanced;
    }

    public bool HandleAutoStepRequested()
    {
        PauseAtMedalBoundary();
        if (!CanAutoAdvance)
        {
            return false;
        }

        var resolvingBelowBoundary = StartupPhase == PresentationStartupPhase.ResolvingBelowMedalBoundary;
        var advanced = TryAdvanceStep(autoTriggered: true);
        if (resolvingBelowBoundary)
        {
            if (!advanced)
            {
                // No remaining steps: leave the completed scoreboard visible.
                State = PresentationRowState.RowCompleteReadyToAdvance;
                StartupPhase = PresentationStartupPhase.Normal;
            }
            else
                PauseAtMedalBoundary();
        }
        if (!advanced)
            IsAutoAdvanceBatchActive = false;
        return advanced;
    }

    private void PauseAtMedalBoundary()
    {
        // This is a final-rank boundary, not an award-bearing team identity. A medal
        // candidate still below this row must be revealed and allowed to move upward.
        if (StartupPhase == PresentationStartupPhase.ResolvingBelowMedalBoundary &&
            State == PresentationRowState.RowInProgress &&
            FocusedRowIndex >= 0 && FocusedRowIndex <= _lastMedalRowIndex)
            StartupPhase = PresentationStartupPhase.AwaitingMedalBoundary;
    }

    private bool TryAdvanceStep(bool autoTriggered)
    {
        if (!IsInitialized || !IsStarted)
        {
            return false;
        }

        Trace.WriteLine($"[PresentationStageVM] StateBefore: state={State}, focusIndex={FocusedRowIndex}, auto={autoTriggered}");
        switch (State)
        {
            case PresentationRowState.RowInProgress:
                if (FocusedRowIndex < 0 || FocusedRowIndex >= PreFreezeRows.Count)
                {
                    Trace.WriteLine($"[PresentationStageVM] InvalidFocusIndex: focusIndex={FocusedRowIndex}, rowCount={PreFreezeRows.Count}");
                    return false;
                }

                var teamId = PreFreezeRows[FocusedRowIndex].TeamId;
                if (HasPendingReveal(teamId))
                {
                    Trace.WriteLine($"[PresentationStageVM] Action: reveal, focusIndex={FocusedRowIndex}");
                    var revealOutcome = RunReveal();
                    if (revealOutcome.NeedResort)
                    {
                        _pendingResortSolvedTeamId = revealOutcome.SolvedTeamId;
                        State = PresentationRowState.RowInProgressAwaitResort;
                    }
                    else
                    {
                        _pendingResortSolvedTeamId = null;
                        State = PresentationRowState.RowInProgress;
                    }
                }
                else
                {
                    Trace.WriteLine($"[PresentationStageVM] TeamNoPendingReveal: focusIndex={FocusedRowIndex}");
                    if (StartupPhase != PresentationStartupPhase.ResolvingBelowMedalBoundary && HasAwards(teamId))
                    {
                        if (IsBatchAwardPageEnabled && _batchTeamIds.Contains(teamId) &&
                            !_currentBatchTeamIds.Contains(teamId))
                            _currentBatchTeamIds.Add(teamId);

                        ShowAwardOverlay(teamId);
                        State = PresentationRowState.RowCompleteAwardShowing;

                        // The top three are revealed manually: pause the batch so a click is
                        // required before advancing to the next team's award page.
                        if (_topThreeRanks.ContainsKey(teamId))
                            IsAutoAdvanceBatchActive = false;
                    }
                    else
                    {
                        Trace.WriteLine("[PresentationStageVM] Action: move_up");
                        if (!RunMoveUp())
                        {
                            return false;
                        }

                        State = PresentationRowState.RowInProgress;
                    }
                }

                break;
            case PresentationRowState.RowInProgressAwaitResort:
                ResortScoreboard(_pendingResortSolvedTeamId);
                _pendingResortSolvedTeamId = null;
                State = PresentationRowState.RowInProgress;
                break;
            case PresentationRowState.RowCompleteAwardShowing:
                HideAwardOverlay();
                State = PresentationRowState.RowCompleteReadyToAdvance;
                // Let the final individual award page finish before pausing at the batch boundary.
                PauseAtMedalBatchBoundary(PreFreezeRows[FocusedRowIndex].TeamId);
                break;
            case PresentationRowState.RowCompleteReadyToAdvance:
                if (!RunMoveUp())
                {
                    return false;
                }

                State = PresentationRowState.RowInProgress;
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }
        Trace.WriteLine($"[PresentationStageVM] StateAfter: state={State}");
        return true;
    }

    private void RequestExit()
    {
        ExitRequested?.Invoke();
    }

    private void RefreshSessionStatus()
    {
        OnPropertyChanged(nameof(SessionStatus));
        OnPropertyChanged(nameof(CanAutoAdvance));
    }

    private void InitializeMedalBatchTracking(ContestState contestState)
    {
        _medalByTeamId.Clear();
        _batchSizeByGroup.Clear();
        _batchTeamIds.Clear();
        _topThreeRanks.Clear();
        _medalBatchEndTeamIds.Clear();
        var presentedTeamIds = PreFreezeRows.Select(row => row.TeamId).ToHashSet(StringComparer.Ordinal);

        foreach (var tier in new[] { "gold", "silver", "bronze" })
        {
            var medalId = $"medal-{tier}";
            // Prefer medals assigned in the GUI over the original event-feed allocation.
            // DOMjudge exports the same tiers with the words in the opposite order.
            if (!contestState.Awards.TryGetValue(medalId, out var award) &&
                !contestState.Awards.TryGetValue($"{tier}-medal", out award))
                continue;

            _batchSizeByGroup[medalId] = award.BatchSize;

            foreach (var teamId in award.TeamIds)
                if (presentedTeamIds.Contains(teamId))
                    _medalByTeamId.TryAdd(teamId, medalId);
        }

        // The top three medal recipients are presented individually rather than inside a
        // medal batch. Non-medal teams (such as starred teams) must not occupy these places.
        var rank = 1;
        foreach (var team in contestState.LeaderboardFinalized
                     .Where(team => _medalByTeamId.ContainsKey(team.TeamId))
                     .Take(3))
            _topThreeRanks[team.TeamId] = rank++;

        foreach (var teamId in presentedTeamIds)
        {
            if (_topThreeRanks.ContainsKey(teamId))
                continue;

            if (!_medalByTeamId.TryGetValue(teamId, out var tier) ||
                !_batchSizeByGroup.TryGetValue(tier, out var batchSize) ||
                batchSize <= 0)
                continue;

            _batchTeamIds.Add(teamId);
        }

        if (!IsBatchAwardPageEnabled)
            return;

        // ContestState.Awards is the current selection, including any reloaded awards.json.
        // Freeze the batch endpoints in final rank order so resorting and extra awards
        // cannot change the count, and each medal tier starts its own sequence of batches.
        var medalTeamsByTier = contestState.LeaderboardFinalized
            .Where(team => _batchTeamIds.Contains(team.TeamId))
            .Reverse()
            .GroupBy(team => _medalByTeamId[team.TeamId]);
        foreach (var tierTeams in medalTeamsByTier)
        {
            var winners = tierTeams.ToList();
            var batchSize = _batchSizeByGroup[tierTeams.Key];
            for (var i = 0; i < winners.Count; i++)
                if ((i + 1) % batchSize == 0 || i == winners.Count - 1)
                    _medalBatchEndTeamIds.Add(winners[i].TeamId);
        }

        Trace.WriteLine($"[PresentationStageVM] BatchState: presented={presentedTeamIds.Count} medals={_medalByTeamId.Count} batchTeams={_batchTeamIds.Count} endpoints={_medalBatchEndTeamIds.Count}");
        Trace.WriteLine($"[PresentationStageVM] BatchSizes: {string.Join(", ", _batchSizeByGroup.Select(kv => $"{kv.Key}={kv.Value}"))}");
        Trace.WriteLine($"[PresentationStageVM] TopThree: {string.Join(", ", _topThreeRanks.Select(kv => $"{kv.Key}:{kv.Value}"))}");
    }

    private void PauseAtMedalBatchBoundary(string teamId)
    {
        if (IsBatchAwardPageEnabled &&
            (_medalBatchEndTeamIds.Contains(teamId) || FocusedRowIndex == 0))
        {
            IsAutoAdvanceBatchActive = false;
            ShowBatchAward();
        }
    }

    private void ShowBatchAward()
    {
        if (!IsBatchAwardPageEnabled || _contestState is null || _currentBatchTeamIds.Count == 0)
            return;

        ClearBatchAward();
        var teams = new List<BatchAwardTeamViewModel>();
        foreach (var teamId in _currentBatchTeamIds)
        {
            var row = PreFreezeRows.FirstOrDefault(item => item.TeamId == teamId);
            if (row is null)
                continue;

            _contestState.Teams.TryGetValue(teamId, out var team);
            var teamName = !string.IsNullOrWhiteSpace(team?.DisplayName) ? team.DisplayName : row.TeamName;
            var photoPath = BuildTeamPhotoPath(teamId);
            var photo = _awardImages.Take(teamId, photoPath, BatchTeamPhotoDecodeWidth);
            teams.Add(new BatchAwardTeamViewModel(teamName, row.TeamLogoImage, photo));
        }

        if (teams.Count > 0)
        {
            BatchAward = new BatchAwardViewModel(teams, _loadedConfig.Presentation.BatchNameScrollCycleSeconds,
                _loadedConfig.Presentation.BatchNameWidthRatio);
            PreloadUpcomingAwards();
        }
    }

    private void ClearBatchAward()
    {
        var previous = BatchAward;
        BatchAward = null;
        previous?.Dispose();
    }

    private void InitializePresentationRows(ContestState contestState)
    {
        _orderedProblems.Clear();
        _orderedProblems.AddRange(contestState.Problems.Values
            .OrderBy(problem => problem.Ordinal)
            .ThenBy(problem => problem.Label, StringComparer.Ordinal)
            .Select(problem => new ProblemDisplayInfo(
                problem.Id,
                string.IsNullOrWhiteSpace(problem.Label) ? problem.ShortName : problem.Label))
            .ToList());

        PreFreezeRows.Clear();

        _pendingRevealsByTeamId.Clear();
        for (var i = 0; i < contestState.LeaderboardPreFreeze.Count; i++)
        {
            var team = CloneTeamStatus(contestState.LeaderboardPreFreeze[i]);
            var pendingProblemIds = team.ProblemStats
                .Where(kv => kv.Value.AttemptedDuringFreeze)
                .OrderBy(kv => kv.Key)
                .Select(kv => kv.Key);

            _pendingRevealsByTeamId[team.TeamId] = new Queue<string>(pendingProblemIds);

            var teamLogo = LoadPinnedLogo(BuildAffiliationLogoPath(team.TeamAffiliation), ScoreboardLogoDecodeWidth);
            var rowVm = new PreFreezeScoreboardRowViewModel(
                team,
                i + 1,
                _orderedProblems,
                teamLogo);
            PreFreezeRows.Add(rowVm);
        }
    }

    private int FindInitialFocusedRowIndex()
    {
        for (var row = PreFreezeRows.Count - 1; row >= 0; row--)
        {
            var teamId = PreFreezeRows[row].TeamId;
            if (HasPendingReveal(teamId) || HasAwards(teamId))
            {
                return row;
            }
        }

        return -1;
    }

    private RevealOutcome Reveal()
    {
        if (FocusedRowIndex < 0 || FocusedRowIndex >= PreFreezeRows.Count)
        {
            return RevealOutcome.None;
        }

        var teamRow = PreFreezeRows[FocusedRowIndex];
        var team = teamRow.TeamStatus;
        if (!_pendingRevealsByTeamId.TryGetValue(team.TeamId, out var pending) || pending.Count == 0)
        {
            return RevealOutcome.None;
        }

        var problemId = pending.Dequeue();
        if (!team.ProblemStats.TryGetValue(problemId, out var stat))
        {
            return RevealOutcome.None;
        }

        stat.AttemptedDuringFreeze = false;
        var solved = false;
        if (stat.Solved)
        {
            solved = true;
            team.TotalPoints += 1;
            team.TotalPenalty += stat.Penalty;

            if (stat.FirstAcTime.HasValue && (!team.LastAcTime.HasValue || stat.FirstAcTime > team.LastAcTime))
            {
                team.LastAcTime = stat.FirstAcTime;
            }
        }

        teamRow.RefreshFromSource();
        return new RevealOutcome(true, solved, solved, solved ? team.TeamId : null);
    }

    private bool MoveUp()
    {
        if (FocusedRowIndex <= 0 || FocusedRowIndex >= PreFreezeRows.Count)
        {
            return false;
        }

        FocusedRowIndex -= 1;
        Trace.WriteLine($"[PresentationStageVM] MoveUpApplied: newFocusIndex={FocusedRowIndex}");
        return true;
    }

    private RevealOutcome RunReveal()
    {
        if (!CanReveal())
        {
            return RevealOutcome.None;
        }

        var outcome = Reveal();
        if (!outcome.Applied)
        {
            return RevealOutcome.None;
        }

        RevealCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        RefreshSessionStatus();
        return outcome;
    }

    private bool RunMoveUp()
    {
        if (!CanMoveUp())
        {
            return false;
        }

        if (!MoveUp())
        {
            return false;
        }

        RevealCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        RefreshSessionStatus();
        return true;
    }

    private bool CanReveal()
    {
        if (!IsInitialized || !IsStarted ||
            StartupPhase is not (PresentationStartupPhase.Normal or PresentationStartupPhase.ResolvingBelowMedalBoundary) ||
            FocusedRowIndex < 0 || FocusedRowIndex >= PreFreezeRows.Count)
        {
            return false;
        }

        return HasPendingReveal(PreFreezeRows[FocusedRowIndex].TeamId);
    }

    private bool CanMoveUp()
    {
        return FocusedRowIndex > 0 && FocusedRowIndex < PreFreezeRows.Count && IsInitialized && IsStarted &&
               StartupPhase is PresentationStartupPhase.Normal or PresentationStartupPhase.ResolvingBelowMedalBoundary;
    }

    private bool HasPendingReveal(string teamId)
    {
        return _pendingRevealsByTeamId.TryGetValue(teamId, out var queue) && queue.Count > 0;
    }

    private bool HasAwards(string teamId)
    {
        if (string.IsNullOrWhiteSpace(teamId) || _contestState is null)
        {
            return false;
        }

        // The top three finishers always get an award page (champion/runner-up/third place).
        if (_topThreeRanks.ContainsKey(teamId))
        {
            return true;
        }

        foreach (var award in _contestState.Awards.Values)
        {
            if (award.TeamIds.Contains(teamId, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void ShowAwardOverlay(string teamId)
    {
        if (string.IsNullOrWhiteSpace(teamId) || _contestState is null)
        {
            HideAwardOverlay();
            return;
        }

        var row = PreFreezeRows.FirstOrDefault(r => string.Equals(r.TeamId, teamId, StringComparison.Ordinal));
        var teamName = row?.TeamName;
        var teamAffiliation = row?.TeamStatus.TeamAffiliation;
        if (string.IsNullOrWhiteSpace(teamName) &&
            _contestState.Teams.TryGetValue(teamId, out var team))
        {
            teamName = string.IsNullOrWhiteSpace(team.DisplayName) ? team.Name : team.DisplayName;
        }

        AwardTeamName = teamName ?? teamId;
        AwardText = BuildAwardText(teamId);
        SetAwardBackgroundImage(_awardImages.Take(teamId, BuildTeamPhotoPath(teamId), CalculateAwardBackgroundDecodeWidth()));
        AwardAffiliationLogoImage = _awardImages.Take(teamId, BuildAffiliationLogoPath(teamAffiliation), AwardAffiliationLogoDecodeWidth);
        IsAwardOverlayVisible = true;
        Trace.WriteLine(
            $"[PresentationStageVM] AwardOverlayShow: teamId={teamId}, teamName={AwardTeamName}, hasPhoto={AwardBackgroundImage is not null}, hasAffiliationLogo={AwardAffiliationLogoImage is not null}");
        _upcomingAwards.RemoveAll(team => team.TeamId == teamId);
        PreloadUpcomingAwards();
    }

    private void HideAwardOverlay()
    {
        IsAwardOverlayVisible = false;
        SetAwardBackgroundImage(null);
        AwardAffiliationLogoImage = null;
        AwardTeamName = string.Empty;
        AwardText = string.Empty;
    }

    private string BuildAwardText(string teamId)
    {
        if (_contestState is null)
        {
            return string.Empty;
        }

        // The top three finishers show their finishing title, the gold medal, and any other
        // non-medal awards they have won.
        if (_topThreeRanks.TryGetValue(teamId, out var topRank))
        {
            var titleLines = new List<string>
            {
                topRank switch
                {
                    1 => "Contest 1st",
                    2 => "Contest 2nd",
                    3 => "Contest 3rd",
                    _ => throw new ArgumentOutOfRangeException(nameof(topRank), topRank, "topRank must be  1、2 or 3")
                },
                "Gold Medal"
            };

            foreach (var award in _contestState.Awards.Values)
            {
                if (MedalAwardIds.Contains(award.Id) ||
                    !award.TeamIds.Contains(teamId, StringComparer.Ordinal))
                    continue;

                var label = string.IsNullOrWhiteSpace(award.Citation) ? award.Id : award.Citation;
                if (!string.IsNullOrWhiteSpace(label))
                    titleLines.Add(label);
            }

            var titleBuilder = new StringBuilder();
            foreach (var line in titleLines.Distinct(StringComparer.Ordinal))
                titleBuilder.AppendLine(line);
            return titleBuilder.ToString().TrimEnd();
        }

        var lines = new List<string>();
        foreach (var award in _contestState.Awards.Values)
        {
            if (!award.TeamIds.Contains(teamId, StringComparer.Ordinal))
            {
                continue;
            }

            var label = string.IsNullOrWhiteSpace(award.Citation) ? award.Id : award.Citation;
            if (!string.IsNullOrWhiteSpace(label))
            {
                lines.Add(label);
            }
        }

        if (lines.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var line in lines.Distinct(StringComparer.Ordinal))
        {
            builder.AppendLine(line);
        }

        return builder.ToString().TrimEnd();
    }

    private string? BuildTeamPhotoPath(string teamId)
    {
        var teamPhotoExtension = _loadedConfig.Presentation.TeamPhotoExtension?.Trim().TrimStart('.');
        if (!string.IsNullOrWhiteSpace(_dataPath) &&
            !string.IsNullOrWhiteSpace(teamId) &&
            !string.IsNullOrWhiteSpace(teamPhotoExtension))
        {
            var primaryPath = Path.Combine(_dataPath, "teams", $"{teamId}.{teamPhotoExtension}");
            if (File.Exists(primaryPath))
            {
                return primaryPath;
            }
        }

        var fallbackPath = _loadedConfig.Presentation.TeamPhotoFallbackPath;
        if (string.IsNullOrWhiteSpace(fallbackPath))
        {
            return null;
        }

        if (Path.IsPathRooted(fallbackPath))
        {
            return File.Exists(fallbackPath) ? fallbackPath : null;
        }

        if (string.IsNullOrWhiteSpace(_dataPath))
        {
            return File.Exists(fallbackPath) ? fallbackPath : null;
        }

        var combinedPath = Path.Combine(_dataPath, fallbackPath);
        return File.Exists(combinedPath) ? combinedPath : (File.Exists(fallbackPath) ? fallbackPath : null);
    }

    private string? BuildAffiliationLogoPath(string? teamAffiliation)
    {
        if (string.IsNullOrWhiteSpace(_dataPath) ||
            string.IsNullOrWhiteSpace(teamAffiliation) ||
            string.IsNullOrWhiteSpace(_loadedConfig.Presentation.LogoExtension))
        {
            return null;
        }

        var extension = _loadedConfig.Presentation.LogoExtension.Trim().TrimStart('.');
        if (string.IsNullOrWhiteSpace(extension))
        {
            return null;
        }

        var candidatePath = Path.Combine(_dataPath, "affiliations", $"{teamAffiliation}.{extension}");
        return File.Exists(candidatePath) ? candidatePath : null;
    }

    private int CalculateAwardBackgroundDecodeWidth()
    {
        if (_viewportWidth <= 0)
        {
            return AwardBackgroundDecodeFallbackWidth;
        }

        var scaledWidth = (int)Math.Round(
            _viewportWidth * AwardBackgroundDecodeViewportScale,
            MidpointRounding.AwayFromZero);
        return Math.Clamp(scaledWidth, AwardBackgroundDecodeMinWidth, AwardBackgroundDecodeMaxWidth);
    }

    private void PreloadUpcomingAwards()
    {
        var requests = new List<AwardImageKey>();
        var width = CalculateAwardBackgroundDecodeWidth();
        foreach (var team in _upcomingAwards.Take(IndividualAwardLookahead))
        {
            if (BuildTeamPhotoPath(team.TeamId) is { } photo)
                requests.Add(new AwardImageKey(team.TeamId, photo, width));
            if (BuildAffiliationLogoPath(team.TeamAffiliation) is { } logo)
                requests.Add(new AwardImageKey(team.TeamId, logo, AwardAffiliationLogoDecodeWidth));
        }

        if (IsBatchAwardPageEnabled)
        {
            var batch = _upcomingAwards.Select(team => team.TeamId).Where(_batchTeamIds.Contains);
            if (!IsBatchAwardVisible)
                batch = _currentBatchTeamIds.Concat(batch);

            foreach (var teamId in batch.Take(BatchPhotoLookahead))
            {
                if (BuildTeamPhotoPath(teamId) is { } photo)
                    requests.Add(new AwardImageKey(teamId, photo, BatchTeamPhotoDecodeWidth));
                if (_medalBatchEndTeamIds.Contains(teamId))
                    break;
            }
        }

        _awardImages.Update(requests);
    }

    private Bitmap? LoadPinnedLogo(string? path, int decodeWidth)
    {
        return _logoCache.GetOrAdd(path, decodeWidth, pin: true, LoadBitmapDecodedToWidth);
    }

    private void SetAwardBackgroundImage(Bitmap? newImage)
    {
        if (ReferenceEquals(_awardBackgroundImage, newImage))
        {
            return;
        }

        var previous = _awardBackgroundImage;
        _awardBackgroundImage = newImage;
        OnPropertyChanged(nameof(AwardBackgroundImage));
        previous?.Dispose();
    }

    private static Bitmap? LoadBitmapDecodedToWidth(string path, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || decodeWidth <= 0)
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.MediumQuality);
        }
        catch
        {
            return null;
        }
    }

    private void RefreshRanks()
    {
        for (var i = 0; i < PreFreezeRows.Count; i++)
        {
            PreFreezeRows[i].SetRank(i + 1);
        }
    }

    private void ResortScoreboard(string? solvedTeamId)
    {
        if (FocusedRowIndex < 0 || FocusedRowIndex >= PreFreezeRows.Count)
        {
            return;
        }

        var preservedIndex = FocusedRowIndex;
        var oldIndexByTeamId = new Dictionary<string, int>(PreFreezeRows.Count, StringComparer.Ordinal);
        for (var i = 0; i < PreFreezeRows.Count; i++)
        {
            oldIndexByTeamId[PreFreezeRows[i].TeamId] = i;
        }

        var sortedRows = PreFreezeRows.OrderBy(row => row.TeamStatus).ToList();
        for (var targetIndex = 0; targetIndex < sortedRows.Count; targetIndex++)
        {
            var row = sortedRows[targetIndex];
            var currentIndex = PreFreezeRows.IndexOf(row);
            if (currentIndex >= 0 && currentIndex != targetIndex)
            {
                PreFreezeRows.Move(currentIndex, targetIndex);
            }
        }

        // Keep focus at the same index so presentation continues with the next team at this rank.
        if (PreFreezeRows.Count == 0)
        {
            FocusedRowIndex = -1;
        }
        else
        {
            var clampedIndex = Math.Clamp(preservedIndex, 0, PreFreezeRows.Count - 1);
            if (clampedIndex == FocusedRowIndex)
            {
                // After collection moves, ListBox can keep selected *item* while index value is unchanged.
                // Pulse SelectedIndex through -1 to force container :selected state refresh.
                _focusedRowIndex = -1;
                OnPropertyChanged(nameof(FocusedRowIndex));
                _focusedRowIndex = clampedIndex;
                OnPropertyChanged(nameof(FocusedRowIndex));
                RefreshSessionStatus();
            }
            else
            {
                FocusedRowIndex = clampedIndex;
            }
        }

        if (!string.IsNullOrWhiteSpace(solvedTeamId) &&
            oldIndexByTeamId.TryGetValue(solvedTeamId, out var oldIndex))
        {
            var newIndex = -1;
            for (var i = 0; i < PreFreezeRows.Count; i++)
            {
                if (string.Equals(PreFreezeRows[i].TeamId, solvedTeamId, StringComparison.Ordinal))
                {
                    newIndex = i;
                    break;
                }
            }

            if (newIndex >= 0 && newIndex < oldIndex)
            {
                _moveUpAnimationRequestCounter += 1;
                MoveUpAnimationRequest = new MoveUpAnimationRequest(
                    solvedTeamId,
                    oldIndex,
                    newIndex,
                    _moveUpAnimationRequestCounter);
            }
        }

        RefreshRanks();
        RevealCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        RefreshSessionStatus();
    }

    private static TeamStatus CloneTeamStatus(TeamStatus source)
    {
        var clone = new TeamStatus(source.TeamId, source.TeamName, source.TeamAffiliation, source.Sortorder)
        {
            TotalPoints = source.TotalPoints,
            TotalPenalty = source.TotalPenalty,
            LastAcTime = source.LastAcTime
        };

        foreach (var (problemId, stat) in source.ProblemStats)
        {
            clone.ProblemStats[problemId] = CloneProblemStat(stat);
        }

        return clone;
    }

    private static ProblemStat CloneProblemStat(ProblemStat source)
    {
        return new ProblemStat
        {
            Solved = source.Solved,
            AttemptedDuringFreeze = source.AttemptedDuringFreeze,
            Penalty = source.Penalty,
            SubmissionsBeforeSolved = source.SubmissionsBeforeSolved,
            FirstAcTime = source.FirstAcTime,
            LastSubmissionTime = source.LastSubmissionTime
        };
    }

    private readonly record struct AwardImageKey(string TeamId, string Path, int Width);

    private sealed class AwardImagePreloader
    {
        private const long MaxBytes = 64L * 1024 * 1024;
        private readonly object _gate = new();
        private readonly Dictionary<AwardImageKey, Bitmap> _ready = [];
        private List<AwardImageKey> _pending = [];
        private AwardImageKey? _decoding;
        private bool _running;
        private long _readyBytes;

        internal void Update(List<AwardImageKey> requests)
        {
            lock (_gate)
            {
                foreach (var (key, bitmap) in _ready)
                {
                    if (requests.Contains(key))
                        continue;

                    _ready.Remove(key);
                    _readyBytes -= BoundedBitmapCache.EstimateApproxBytes(bitmap);
                    bitmap.Dispose();
                }

                if (_decoding is { } current && !requests.Contains(current))
                    _decoding = null;

                _pending = requests.Where(key => !_ready.ContainsKey(key)).Distinct().ToList();
                if (_running || _pending.Count == 0)
                    return;

                _running = true;
                _ = Task.Run(DecodePending);
            }
        }

        internal void Cancel() => Update([]);

        internal Bitmap? Take(string teamId, string? path, int width)
        {
            if (path is null)
                return null;

            var key = new AwardImageKey(teamId, path, width);
            lock (_gate)
            {
                while (_decoding == key)
                    Monitor.Wait(_gate);

                if (_ready.Remove(key, out var bitmap))
                {
                    _readyBytes -= BoundedBitmapCache.EstimateApproxBytes(bitmap);
                    return bitmap;
                }

                _pending.Remove(key);
            }

            return LoadBitmapDecodedToWidth(path, width);
        }

        private void DecodePending()
        {
            while (true)
            {
                AwardImageKey key;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        _running = false;
                        return;
                    }

                    key = _pending[0];
                    _decoding = key;
                }

                var bitmap = LoadBitmapDecodedToWidth(key.Path, key.Width);
                var bytes = bitmap is null ? 0 : BoundedBitmapCache.EstimateApproxBytes(bitmap);
                lock (_gate)
                {
                    if (_decoding == key)
                    {
                        _pending.Remove(key);
                        if (bitmap is not null && bytes <= MaxBytes - _readyBytes)
                        {
                            _ready.Add(key, bitmap);
                            _readyBytes += bytes;
                            bitmap = null;
                        }
                    }

                    _decoding = null;
                    Monitor.PulseAll(_gate);
                }
                bitmap?.Dispose();
            }
        }
    }

    private sealed class BoundedBitmapCache
    {
        private readonly int _maxItems;
        private readonly long _maxApproxBytes;
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<CacheEntry> _lru = new();
        private long _currentApproxBytes;

        internal BoundedBitmapCache(int maxItems, long maxApproxBytes)
        {
            _maxItems = Math.Max(1, maxItems);
            _maxApproxBytes = Math.Max(1, maxApproxBytes);
        }

        internal Bitmap? GetOrAdd(string? path, int decodeWidth, bool pin, Func<string, int, Bitmap?> loader)
        {
            if (string.IsNullOrWhiteSpace(path) || decodeWidth <= 0)
            {
                return null;
            }

            var key = BuildCacheKey(path, decodeWidth);
            if (_entries.TryGetValue(key, out var existingNode))
            {
                if (pin && !existingNode.Value.Pinned)
                {
                    existingNode.Value = existingNode.Value with { Pinned = true };
                }

                _lru.Remove(existingNode);
                _lru.AddFirst(existingNode);
                return existingNode.Value.Bitmap;
            }

            var bitmap = loader(path!, decodeWidth);
            if (bitmap is null)
            {
                return null;
            }

            var approxBytes = EstimateApproxBytes(bitmap);
            var entry = new CacheEntry(key, bitmap, approxBytes, pin);
            var node = _lru.AddFirst(entry);
            _entries[key] = node;
            _currentApproxBytes += approxBytes;
            Trim();
            return bitmap;
        }

        internal void Clear()
        {
            foreach (var entry in _lru)
            {
                entry.Bitmap.Dispose();
            }

            _entries.Clear();
            _lru.Clear();
            _currentApproxBytes = 0;
        }

        private void Trim()
        {
            while (_entries.Count > _maxItems || _currentApproxBytes > _maxApproxBytes)
            {
                var node = FindEvictionCandidate();
                if (node is null)
                {
                    return;
                }

                Evict(node);
            }
        }

        private LinkedListNode<CacheEntry>? FindEvictionCandidate()
        {
            var node = _lru.Last;
            while (node is not null && node.Value.Pinned)
            {
                node = node.Previous;
            }

            return node;
        }

        private void Evict(LinkedListNode<CacheEntry> node)
        {
            var entry = node.Value;
            _entries.Remove(entry.Key);
            _lru.Remove(node);
            _currentApproxBytes -= entry.ApproxBytes;
            entry.Bitmap.Dispose();
        }

        internal static long EstimateApproxBytes(Bitmap bitmap)
        {
            var pixelSize = bitmap.PixelSize;
            return Math.Max(1L, (long)pixelSize.Width * pixelSize.Height * 4);
        }

        private static string BuildCacheKey(string path, int decodeWidth)
        {
            return $"{decodeWidth}:{path}";
        }

        private readonly record struct CacheEntry(string Key, Bitmap Bitmap, long ApproxBytes, bool Pinned);
    }
}

public readonly record struct RevealOutcome(bool Applied, bool Solved, bool NeedResort, string? SolvedTeamId)
{
    public static RevealOutcome None => new(false, false, false, null);
}

public sealed record MoveUpAnimationRequest(string TeamId, int FromIndex, int ToIndex, long RequestId);

public enum PresentationStartupPhase
{
    Inactive,
    BrowsingFrozenScoreboard,
    ResolvingBelowMedalBoundary,
    AwaitingMedalBoundary,
    Normal
}

public enum PresentationRowState
{
    RowInProgress,
    RowInProgressAwaitResort,
    RowCompleteAwardShowing,
    RowCompleteReadyToAdvance
}

public sealed class PreFreezeScoreboardRowViewModel : ViewModelBase
{
    private readonly IReadOnlyList<ProblemDisplayInfo> _orderedProblems;
    private readonly TeamStatus _source;
    private int _rank;

    public PreFreezeScoreboardRowViewModel(
        TeamStatus source,
        int rank,
        IReadOnlyList<ProblemDisplayInfo> orderedProblems,
        Bitmap? teamLogoImage)
    {
        _source = source;
        _orderedProblems = orderedProblems;
        _rank = rank;
        TeamLogoImage = teamLogoImage;
        ProblemCells = BuildProblemCells(orderedProblems, source.ProblemStats);
    }

    public int Rank
    {
        get => _rank;
        private set => SetProperty(ref _rank, value);
    }

    public Bitmap? TeamLogoImage { get; }

    internal string TeamId => _source.TeamId;
    internal TeamStatus TeamStatus => _source;
    public string TeamName => _source.TeamName;
    public int TotalPoints => _source.TotalPoints;
    public long TotalPenalty => _source.TotalPenalty;
    public ObservableCollection<ProblemStatusCellViewModel> ProblemCells { get; }
    public int ProblemCellCount => ProblemCells.Count;

    public void SetRank(int rank)
    {
        Rank = rank;
    }

    public void RefreshFromSource()
    {
        OnPropertyChanged(nameof(TotalPoints));
        OnPropertyChanged(nameof(TotalPenalty));
        UpdateProblemCells();
    }

    private static ObservableCollection<ProblemStatusCellViewModel> BuildProblemCells(
        IReadOnlyList<ProblemDisplayInfo> orderedProblems,
        Dictionary<string, ProblemStat> problemStats)
    {
        var cells = new ObservableCollection<ProblemStatusCellViewModel>();

        foreach (var problem in orderedProblems)
        {
            cells.Add(CreateProblemCell(problem, problemStats));
        }

        return cells;
    }

    private void UpdateProblemCells()
    {
        for (var i = 0; i < _orderedProblems.Count; i++)
        {
            var problem = _orderedProblems[i];
            var (text, background) = BuildProblemCellValue(problem, _source.ProblemStats);

            if (i >= ProblemCells.Count)
            {
                ProblemCells.Add(new ProblemStatusCellViewModel(text, background));
                continue;
            }

            ProblemCells[i].Update(text, background);
        }

        while (ProblemCells.Count > _orderedProblems.Count)
        {
            ProblemCells.RemoveAt(ProblemCells.Count - 1);
        }

        OnPropertyChanged(nameof(ProblemCellCount));
    }

    private static ProblemStatusCellViewModel CreateProblemCell(
        ProblemDisplayInfo problem,
        Dictionary<string, ProblemStat> problemStats)
    {
        var (text, background) = BuildProblemCellValue(problem, problemStats);
        return new ProblemStatusCellViewModel(text, background);
    }

    private static (string Text, string Background) BuildProblemCellValue(
        ProblemDisplayInfo problem,
        Dictionary<string, ProblemStat> problemStats)
    {
        problemStats.TryGetValue(problem.Id, out var stat);
        var text = stat is { SubmissionsBeforeSolved: > 0 }
            ? $"{stat.SubmissionsBeforeSolved}-{stat.LastSubmissionTime}"
            : problem.Label;

        var background = stat switch
        {
            { AttemptedDuringFreeze: true } => "#2B7FFF",
            { Solved: true } => "#31C950",
            { SubmissionsBeforeSolved: > 0 } => "#FB2C36",
            _ => "#62748E"
        };

        return (text, background);
    }
}

public sealed class ProblemDisplayInfo
{
    public ProblemDisplayInfo(string id, string label)
    {
        Id = id;
        Label = label;
    }

    public string Id { get; }
    public string Label { get; }
}

public sealed class ProblemStatusCellViewModel : ViewModelBase
{
    private string _background;
    private string _text;

    public ProblemStatusCellViewModel(string text, string background)
    {
        _text = text;
        _background = background;
    }

    public string Text
    {
        get => _text;
        private set => SetProperty(ref _text, value);
    }

    public string Background
    {
        get => _background;
        private set => SetProperty(ref _background, value);
    }

    public void Update(string text, string background)
    {
        Text = text;
        Background = background;
    }
}
