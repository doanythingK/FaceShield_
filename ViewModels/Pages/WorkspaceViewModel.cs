using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FaceShield.Enums.Workspace; // 🔹 추가
using FaceShield.Services.Analysis;
using FaceShield.Services.Diagnostics;
using FaceShield.Services.FaceDetection;
using FaceShield.Services.Video;
using FaceShield.Services.Workspace;
using FaceShield.ViewModels.Workspace;
using FaceShield.Views.Dialogs;
using System;
using System.Globalization;
using System.IO;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace FaceShield.ViewModels.Pages
{
    public partial class WorkspaceViewModel : ViewModelBase, IDisposable
    {
        public ToolPanelViewModel ToolPanel { get; } = new();
        public FramePreviewViewModel FramePreview { get; }
        public FrameListViewModel FrameList { get; }
        private readonly Action? _onBack;
        private AutoMaskOptions _autoOptions;
        private FaceOnnxDetectorOptions _detectorOptions;
        private FaceDetectorFactoryOptions _detectorFactoryOptions;
        private readonly WorkspaceStateStore? _stateStore;
        private readonly WorkspacePersistenceCoordinator? _workspacePersistence;
        private readonly string? _sourceEvidenceId;
        private readonly IssueReviewCoordinator _issueReview;
        private readonly WorkspaceExportCoordinator _exportCoordinator;
        private readonly AutoMaskRunCoordinator _autoRunCoordinator;
        private readonly WorkspaceSessionPlaybackCoordinator _sessionPlaybackCoordinator;
        // 프레임별 최종 마스크 저장소
        private readonly FrameMaskProvider _maskProvider = new();

        private readonly WorkspaceOperationLifetime _operationLifetime;
        private int _ownedEventHandlersDetached;
        private bool _windowClosePreflightActive;
        private bool _previousNavigationInProgress;

        // 🔹 현재 워크스페이스 모드 (Auto / Manual)
        public WorkspaceMode Mode { get; }

        [ObservableProperty]
        private int autoAnomalyCount;

        [ObservableProperty]
        private bool hasAutoAnomalies;

        public ObservableCollection<IssueEntryViewModel> NoFaceIssueEntries => _issueReview.NoFaceIssueEntries;
        public ObservableCollection<IssueEntryViewModel> LowConfidenceIssueEntries => _issueReview.LowConfidenceIssueEntries;
        public ObservableCollection<IssueEntryViewModel> FlickerIssueEntries => _issueReview.FlickerIssueEntries;

        public bool AutoSummaryVisible => AutoAnomalyCount > 0;
        public string AutoSummaryText => $"문제 프레임 {AutoAnomalyCount}개";

        [ObservableProperty]
        private bool hideResolvedIssues = true;

        [ObservableProperty]
        private bool isSessionLoading;

        [ObservableProperty]
        private int sessionLoadingProgress;

        [ObservableProperty]
        private string? sessionLoadingMessage;

        public bool NeedsAutoResumePrompt => _autoRunCoordinator.NeedsResumePrompt();
        public string? AutoResumeUnavailableReason => _autoRunCoordinator.GetResumeUnavailableReason();

        public int AutoLastProcessedFrame => _autoRunCoordinator.LastProcessedFrame;
        public DateTime AutoLastProcessedAtUtc => _autoRunCoordinator.LastProcessedAtUtc;
        public string? AutoExecutionProviderLabel => _autoRunCoordinator.ExecutionProviderLabel;
        public string? AutoExecutionProviderError => _autoRunCoordinator.ExecutionProviderError;


        public WorkspaceViewModel(string videoPath)
            : this(videoPath, WorkspaceMode.Manual, null, null)
        {
        }

        public WorkspaceViewModel(string videoPath, WorkspaceMode mode)
            : this(videoPath, mode, null, null)
        {
        }

        public WorkspaceViewModel(
            string videoPath,
            WorkspaceMode mode,
            IProgress<int>? loadProgress,
            Action? onBack,
            AutoMaskOptions? autoOptions = null,
            FaceOnnxDetectorOptions? detectorOptions = null,
            WorkspaceStateStore? stateStore = null,
            bool deferSessionInit = false,
            FaceDetectorFactoryOptions? detectorFactoryOptions = null,
            CancellationToken initializationToken = default)
        {
            Mode = mode;
            _onBack = onBack;
            string sourceEvidenceId = AutoRunSignaturePolicy.BuildSourceEvidenceId(videoPath);
            _sourceEvidenceId = string.Equals(
                sourceEvidenceId,
                "unavailable",
                StringComparison.Ordinal)
                ? null
                : sourceEvidenceId;
            _autoOptions = autoOptions ?? new AutoMaskOptions();
            _detectorOptions = detectorOptions ?? new FaceOnnxDetectorOptions();
            _detectorFactoryOptions = detectorFactoryOptions ?? FaceDetectorFactoryOptions.ForOnnx(_detectorOptions);
            _stateStore = stateStore;
            _workspacePersistence = stateStore == null
                ? null
                : new WorkspacePersistenceCoordinator(stateStore, _maskProvider);
            _operationLifetime = new WorkspaceOperationLifetime(ScheduleOwnedResourceDispose);
            initializationToken.ThrowIfCancellationRequested();
            FrameList = new FrameListViewModel(
                videoPath,
                initializationToken);
            FrameList.SetUserNavigationGuard(() => ToolPanel.CanEditWorkspace);
            if (mode == WorkspaceMode.Manual)
                ToolPanel.CurrentMode = EditMode.Brush;
            FramePreview = new FramePreviewViewModel(ToolPanel, _maskProvider);
            _issueReview = new IssueReviewCoordinator(
                _maskProvider,
                _operationLifetime.TryBegin,
                _operationLifetime.End);
            _issueReview.StateChanged += ApplyIssueReviewState;
            _exportCoordinator = new WorkspaceExportCoordinator(
                _maskProvider,
                ToolPanel,
                () => _autoRunCoordinator?.IsRunning == true,
                _operationLifetime.TryBegin,
                _operationLifetime.End,
                ResolveExportOutputPathAsync);
            _autoRunCoordinator = new AutoMaskRunCoordinator(
                Mode,
                _maskProvider,
                FrameList,
                FramePreview,
                ToolPanel,
                _issueReview,
                _exportCoordinator,
                () => _autoOptions,
                () => _detectorOptions,
                () => _detectorFactoryOptions,
                () => HideResolvedIssues,
                _operationLifetime.TryBeginExclusiveProcessing,
                _operationLifetime.EndExclusiveProcessing,
                PersistWorkspaceState);
            _sessionPlaybackCoordinator = new WorkspaceSessionPlaybackCoordinator(
                Mode,
                FrameList,
                FramePreview,
                () => _autoRunCoordinator.IsRunning,
                _autoRunCoordinator.MarkPreviewNeedsExactRefresh,
                _operationLifetime.TryBegin,
                _operationLifetime.End,
                message => ShowErrorDialogAsync("재생 실패", message));
            if (!deferSessionInit)
                _sessionPlaybackCoordinator.Initialize(loadProgress, initializationToken);

            // 🔹 자동/최종 마스크 provider 주입
            FramePreview.SetMaskProvider(_maskProvider);

            ToolPanel.UndoRequested += OnUndoRequested;
            FramePreview.MaskEdited += OnMaskEdited;
            ToolPanel.SaveRequested += OnSaveRequested;

            // 🔹 자동 모드 버튼 → 자동 마스크 생성 연결
            ToolPanel.AutoRequested += OnAutoRequested;
            ToolPanel.AutoCancelRequested += OnAutoCancelRequested;
            ToolPanel.ExportCancelRequested += OnExportCancelRequested;

            _sessionPlaybackCoordinator.ScheduleInitialPreview();
        }

        public async Task EnsureSessionInitializedAsync(
            IProgress<int>? loadProgress,
            CancellationToken cancellationToken = default)
        {
            bool showManualLoading =
                Mode == WorkspaceMode.Manual &&
                !_sessionPlaybackCoordinator.IsInitialized;
            IProgress<int>? effectiveProgress = loadProgress;

            if (showManualLoading)
            {
                IsSessionLoading = true;
                SessionLoadingProgress = 0;
                SessionLoadingMessage = "수동 편집용 영상 플레이어 준비 중...";
                effectiveProgress = new Progress<int>(p =>
                {
                    SessionLoadingProgress = Math.Clamp(p, 0, 100);
                    loadProgress?.Report(p);
                });
            }

            try
            {
                await _sessionPlaybackCoordinator.EnsureInitializedAsync(
                    effectiveProgress,
                    cancellationToken);
            }
            finally
            {
                if (showManualLoading)
                {
                    IsSessionLoading = false;
                    SessionLoadingMessage = null;
                }
            }
        }

        private Task<bool> SaveVideoAsync(
            IProgress<ExportProgress>? exportProgress = null,
            CancellationToken cancellationToken = default,
            bool updateToolPanel = true,
            string? runId = null,
            AutoMaskRunSummary? autoRunSummary = null,
            AutoMaskOptions? autoRunOptions = null)
        {
            return _exportCoordinator.ExportAsync(
                FrameList.VideoPath,
                ToolPanel.BlurRadius,
                exportProgress,
                cancellationToken,
                updateToolPanel,
                runId,
                autoRunSummary,
                autoRunOptions,
                qualityPreset: ToolPanel.ExportQualityPreset);
        }


        private async Task<(string? Path, bool AllowOverwrite)> ResolveExportOutputPathAsync(
            string outputPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(outputPath))
                return (outputPath, false);

            var result = await ShowExportConflictDialogAsync(outputPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result == ExportConflictResult.Overwrite)
                return (outputPath, true);

            if (result == ExportConflictResult.SaveAs)
                return (GetUniqueExportPath(outputPath), false);

            return (null, false);
        }

        private static string GetUniqueExportPath(string outputPath)
        {
            string dir = Path.GetDirectoryName(outputPath) ?? string.Empty;
            string ext = Path.GetExtension(outputPath);
            string baseName = Path.GetFileNameWithoutExtension(outputPath);

            for (int i = 1; i < 10000; i++)
            {
                string candidate = Path.Combine(dir, $"{baseName} ({i}){ext}");
                if (!File.Exists(candidate))
                    return candidate;
            }

            for (int attempt = 0; attempt < 100; attempt++)
            {
                string suffix = Guid.NewGuid().ToString("N")[..8];
                string candidate = Path.Combine(dir, $"{baseName} ({suffix}){ext}");
                if (!File.Exists(candidate))
                    return candidate;
            }

            throw new IOException("덮어쓰지 않는 고유한 내보내기 파일명을 만들 수 없습니다.");
        }

        public Task<bool> RunAutoAsync(
            bool exportAfter,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default,
            IProgress<ExportProgress>? exportProgress = null)
        {
            if (!ToolPanel.CanEditWorkspace ||
                !ToolPanel.IsSessionReady ||
                ToolPanel.IsManualTracking ||
                FramePreview.IsManualTracking ||
                _autoRunCoordinator.IsRunning)
            {
                return Task.FromResult(false);
            }

            // The coordinator acquires the same atomic exclusive lease as
            // manual tracking. Auto-owned export only needs a normal lifetime
            // lease, so it never waits on its parent's exclusive processing gate.
            return _autoRunCoordinator.RunAsync(
                exportAfter,
                progress,
                cancellationToken,
                exportProgress);
        }

        partial void OnAutoAnomalyCountChanged(int value)
        {
            OnPropertyChanged(nameof(AutoSummaryVisible));
            OnPropertyChanged(nameof(AutoSummaryText));
        }

        partial void OnHideResolvedIssuesChanged(bool value)
        {
            _issueReview.SetHideResolved(value);
        }

        private void OnUndoRequested()
            => FramePreview.Undo();

        private async void OnSaveRequested()
        {
            if (!ToolPanel.CanEditWorkspace || _autoRunCoordinator.IsRunning)
                return;

            ToolPanel.IsSaveOperationInProgress = true;
            bool maskPersisted = false;
            try
            {
                FramePreview.PersistCurrentMask();
                maskPersisted = true;
                await SaveVideoAsync();
            }
            catch (Exception ex)
            {
                // SaveRequested is an async-void event; a failed target commit
                // must be reported rather than escaping through the UI loop.
                await ShowExportErrorAsync(ex);
            }
            finally
            {
                try
                {
                    // Do not retry a failed face commit indirectly through a
                    // legacy workspace snapshot while handling its error.
                    PersistWorkspaceState(includePreviewMask: maskPersisted);
                }
                catch (Exception ex)
                {
                    await ShowErrorDialogAsync("워크스페이스 저장 실패", ex.Message);
                }
                finally
                {
                    ToolPanel.IsSaveOperationInProgress = false;
                }
            }
        }

        private async void OnAutoRequested(EditMode previousMode)
        {
            if (!ToolPanel.CanEditWorkspace)
                return;

            try
            {
                if (Mode == WorkspaceMode.Manual)
                {
                    try
                    {
                        await RunAutoSingleFrameAsync();
                    }
                    finally
                    {
                        ToolPanel.CurrentMode = previousMode is EditMode.Brush or EditMode.Eraser
                            ? previousMode
                            : EditMode.None;
                    }
                    return;
                }

                string? resumeUnavailableReason = AutoResumeUnavailableReason;
                if (!string.IsNullOrWhiteSpace(resumeUnavailableReason))
                {
                    await ShowErrorDialogAsync(
                        "자동 작업 이어하기 불가",
                        $"{resumeUnavailableReason}\n\n현재 자동 작업은 처음부터 다시 시작됩니다.");
                }

                await RunAutoAsync(exportAfter: false);
            }
            catch (Exception ex)
            {
                await ShowAutoErrorAsync(ex, isDuringRun: true);
            }
        }

        private void OnAutoCancelRequested()
        {
            _autoRunCoordinator.Cancel();
        }

        private void OnExportCancelRequested()
        {
            _exportCoordinator.Cancel();
        }

        private Task ShowAutoErrorAsync(Exception ex, bool isDuringRun)
        {
            string title = isDuringRun ? "자동 모드 실행 중 오류" : "자동 모드 준비 실패";
            string message = BuildAutoErrorMessage(ex);
            return ShowErrorDialogAsync(title, message);
        }

        private Task ShowExportErrorAsync(Exception ex)
        {
            string title = "내보내기 실패";
            string message = BuildAutoErrorMessage(ex);
            return ShowErrorDialogAsync(title, message);
        }

        private async Task ShowErrorDialogAsync(string title, string message)
        {
            if (!_operationLifetime.TryBegin())
                return;

            try
            {
                var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
                var owner = lifetime?.MainWindow;
                if (owner == null)
                    return;

                var dialog = new ErrorDialog(title, message);
                await dialog.ShowDialog(owner);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WorkspaceViewModel] 오류 대화상자 표시 실패: {ex.Message}");
            }
            finally
            {
                _operationLifetime.End();
            }
        }

        private async Task<ExportConflictResult> ShowExportConflictDialogAsync(
            string outputPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lifetime = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            var owner = lifetime?.MainWindow;
            if (owner == null)
                return ExportConflictResult.Cancel;

            var dialog = new ExportConflictDialog(outputPath);
            Task<ExportConflictResult> dialogTask = dialog.ShowDialog<ExportConflictResult>(owner);
            using var registration = cancellationToken.Register(() =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (dialog.IsVisible)
                        dialog.Close(ExportConflictResult.Cancel);
                }));
            return await dialogTask;
        }

        private static string BuildAutoErrorMessage(Exception ex)
        {
            if (ex is System.IO.FileNotFoundException fnf && !string.IsNullOrWhiteSpace(fnf.FileName))
                return $"{fnf.Message}\n누락 파일: {fnf.FileName}";

            return ex.Message;
        }

        [RelayCommand]
        private async Task GoBack()
        {
            if (_autoRunCoordinator.IsRunning || !ToolPanel.CanNavigateAway)
                return;

            ToolPanel.IsNavigationInProgress = true;
            try
            {
                _sessionPlaybackCoordinator.CancelInitialization();
                if (FrameList.IsPlaying)
                    FrameList.NotifyPlaybackStopped();
                await FramePreview.StopManualOperationsAndWaitAsync();

                try
                {
                    FramePreview.PersistCurrentMask();
                    PersistWorkspaceState(includePreviewMask: false);
                }
                catch (Exception ex)
                {
                    // Leave the current view/editable pixels intact when the
                    // face document cannot be saved; never navigate away.
                    await ShowErrorDialogAsync("워크스페이스 저장 실패", ex.Message);
                    return;
                }

                if (_workspacePersistence != null)
                {
                    try
                    {
                        await _workspacePersistence.FlushAsync();
                    }
                    catch (Exception ex)
                    {
                        await ShowErrorDialogAsync("워크스페이스 저장 실패", ex.Message);
                        return;
                    }
                }

                _onBack?.Invoke();
            }
            finally
            {
                ToolPanel.IsNavigationInProgress = false;
            }
        }

        private Task<bool> RunAutoSingleFrameAsync()
        {
            if (!ToolPanel.CanEditWorkspace ||
                !ToolPanel.IsSessionReady ||
                ToolPanel.IsManualTracking ||
                FramePreview.IsManualTracking ||
                _autoRunCoordinator.IsRunning)
            {
                return Task.FromResult(false);
            }

            return _autoRunCoordinator.RunSingleFrameAsync();
        }

        [RelayCommand]
        private void NextAutoAnomaly()
        {
            JumpAutoAnomaly(forward: true);
        }

        [RelayCommand]
        private void PrevAutoAnomaly()
        {
            JumpAutoAnomaly(forward: false);
        }

        private void JumpAutoAnomaly(bool forward)
        {
            if (!ToolPanel.CanEditWorkspace || _autoRunCoordinator.IsRunning)
                return;

            if (!_issueReview.TryGetAdjacentAnomaly(
                    FrameList.SelectedFrameIndex,
                    forward,
                    out int targetFrame))
            {
                return;
            }

            FrameList.SelectedFrameIndex = targetFrame;
            RefreshIssueTimesInBackground(targetFrame);
        }

        [RelayCommand]
        private void JumpToIssue(int frameIndex)
        {
            if (!ToolPanel.CanEditWorkspace || _autoRunCoordinator.IsRunning)
                return;

            int targetFrame = Math.Clamp(frameIndex, 0, FrameList.TotalFrames - 1);
            FrameList.SelectedFrameIndex = targetFrame;
            RefreshIssueTimesInBackground(targetFrame);
        }

        [RelayCommand]
        private void ReviewAutoAnomalies()
        {
            if (!ToolPanel.CanEditWorkspace || _autoRunCoordinator.IsRunning)
                return;

            if (!_issueReview.TryGetFirstAnomaly(out int targetFrame))
                return;

            FrameList.SelectedFrameIndex = targetFrame;
            RefreshIssueTimesInBackground(targetFrame);
        }

        private void RefreshIssueTimesInBackground(int? preferredFrameIndex = null)
        {
            _issueReview.RefreshTimes(
                FrameList.ThumbnailProvider,
                preferredFrameIndex ?? FrameList.SelectedFrameIndex,
                FrameList.Fps,
                FrameList.SecondsPerScreen);
        }

        private void CancelIssueTimeRefresh()
            => _issueReview.CancelTimeRefresh();

        private void OnMaskEdited(int frameIndex)
            => _issueReview.ResolveIssueForFrame(frameIndex);

        private void ApplyIssueReviewState()
        {
            IssueReviewStateSnapshot state = _issueReview.CreateStateSnapshot();
            FrameList.NoFaceIssueFrames = state.NoFaceFrames;
            FrameList.LowConfidenceIssueFrames = state.LowConfidenceFrames;
            FrameList.FlickerIssueFrames = state.FlickerFrames;
            AutoAnomalyCount = state.Anomalies.Length;
            HasAutoAnomalies = state.Anomalies.Length > 0;
        }

        public void RestoreFromStore(WorkspaceStateStore store)
        {
            if (store == null)
                return;

            if (!store.TryLoadWorkspace(FrameList.VideoPath, Mode, _maskProvider, out var snapshot))
                return;

            if (snapshot == null)
                return;

            ApplySnapshot(snapshot);
        }

        public void UpdateDetectorOptions(FaceOnnxDetectorOptions? options)
        {
            _detectorOptions = options ?? new FaceOnnxDetectorOptions();
            _detectorFactoryOptions = FaceDetectorFactoryOptions.ForOnnx(_detectorOptions);
        }

        public void UpdateDetectorFactoryOptions(FaceDetectorFactoryOptions? options)
        {
            _detectorFactoryOptions = options ?? FaceDetectorFactoryOptions.ForOnnx(new FaceOnnxDetectorOptions());
            _detectorOptions = _detectorFactoryOptions.FaceOnnxOptions ?? new FaceOnnxDetectorOptions();
        }

        public void UpdateAutoOptions(AutoMaskOptions options)
        {
            _autoOptions = options ?? new AutoMaskOptions();
        }

        public void PersistWorkspaceState()
        {
            PersistWorkspaceState(includePreviewMask: true);
        }

        public void PersistWorkspaceStateImmediate()
        {
            // Face-owned edits must be committed even when legacy workspace
            // persistence is not configured for this workspace instance.
            FramePreview.PersistCurrentMask();
            if (_stateStore == null)
                return;

            if (_workspacePersistence != null)
                _workspacePersistence.SaveNow(BuildSnapshot);
            else
                _stateStore.SaveWorkspace(BuildSnapshot(), _maskProvider);
        }

        private void PersistWorkspaceState(bool includePreviewMask)
        {
            if (_workspacePersistence == null || !_operationLifetime.TryBegin())
                return;

            Task saveTask;
            try
            {
                if (includePreviewMask)
                    FramePreview.PersistCurrentMask();

                // The coordinator invokes BuildSnapshot inside _captureGate, then
                // captures masks and publishes this request under the same gate.
                saveTask = _workspacePersistence.QueueSaveAsync(BuildSnapshot);
            }
            catch
            {
                _operationLifetime.End();
                throw;
            }

            _ = ObserveWorkspacePersistenceAsync(saveTask);
        }

        private async Task ObserveWorkspacePersistenceAsync(Task saveTask)
        {
            try
            {
                await saveTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[WorkspacePersistence] background save failed: {ex.Message}");
            }
            finally
            {
                _operationLifetime.End();
            }
        }

        private WorkspaceSnapshot BuildSnapshot()
        {
            WorkspaceAutoExportGateState exportState = _exportCoordinator.GateState;
            AutoMaskRunStateSnapshot autoState = _autoRunCoordinator.CreateStateSnapshot();
            var state = new WorkspaceStateCapture(
                FrameList.VideoPath,
                Mode,
                FrameList.SelectedFrameIndex,
                FrameList.ViewStartSeconds,
                FrameList.SecondsPerScreen,
                FrameList.TimelineExtentSeconds,
                autoState.ResumeIndex,
                autoState.Completed,
                autoState.RunSignature,
                autoState.ExecutionSignature,
                exportState.Required,
                exportState.Passed,
                exportState.Failure,
                exportState.HybridPolicyAvailable,
                exportState.AllowHybridCopy,
                exportState.HybridDisableReasons,
                _sourceEvidenceId);
            return WorkspaceStateMapper.CreateSnapshot(state, DateTimeOffset.Now);
        }

        private void ApplySnapshot(WorkspaceSnapshot snapshot)
        {
            if (snapshot == null)
                return;

            WorkspaceRestoreState state = WorkspaceStateMapper.CreateRestoreState(
                snapshot,
                FrameList.SecondsPerScreen,
                FrameList.TotalFrames,
                FrameList.IsTotalFramesEstimated,
                WorkspaceExportCoordinator.HybridCopyDisabledReason);

            _autoRunCoordinator.RestoreState(
                state.AutoResumeIndex,
                state.AutoCompleted,
                state.AutoRunSignature,
                state.AutoExecutionSignature);
            _exportCoordinator.ApplyGateState(state.ExportGateState);

            FrameList.SecondsPerScreen = state.SecondsPerScreen;
            FrameList.RestoreTimelineExtentSeconds(state.TimelineExtentSeconds);
            FrameList.ViewStartSeconds = WorkspaceStateMapper.ClampViewStart(
                state.RequestedViewStartSeconds,
                FrameList.TimelineExtentSeconds,
                FrameList.SecondsPerScreen);
            FrameList.SelectedFrameIndex = state.SelectedFrameIndex;
        }


        private void DetachOwnedEventHandlers()
        {
            if (Interlocked.Exchange(ref _ownedEventHandlersDetached, 1) != 0)
                return;

            _issueReview.StateChanged -= ApplyIssueReviewState;
            ToolPanel.UndoRequested -= OnUndoRequested;
            ToolPanel.SaveRequested -= OnSaveRequested;
            ToolPanel.AutoRequested -= OnAutoRequested;
            ToolPanel.AutoCancelRequested -= OnAutoCancelRequested;
            ToolPanel.ExportCancelRequested -= OnExportCancelRequested;
            FramePreview.MaskEdited -= OnMaskEdited;
        }

        private void ScheduleOwnedResourceDispose()
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                DisposeOwnedResources();
                return;
            }

            Dispatcher.UIThread.Post(DisposeOwnedResources);
        }

        private void DisposeOwnedResources()
        {
            DetachOwnedEventHandlers();
            _sessionPlaybackCoordinator.Dispose();
            _autoRunCoordinator.Dispose();
            _exportCoordinator.Dispose();
            _issueReview.Dispose();
            _workspacePersistence?.Dispose();
            FramePreview.Dispose();
            FrameList.Dispose();
            _maskProvider.Dispose();
        }

        // Used by cancellable window closing: block new operations, cancel
        // existing work, and wait for all lifetime owners to publish their
        // final state BEFORE SaveNow captures the resume index and masks.
        public async Task PauseAndDrainForWindowCloseAsync()
        {
            if (!_windowClosePreflightActive)
            {
                _previousNavigationInProgress = ToolPanel.IsNavigationInProgress;
                _windowClosePreflightActive = true;
                // While asynchronous native work drains, disallow fresh brush
                // edits that could race the final save snapshot.
                ToolPanel.IsNavigationInProgress = true;
            }
            _operationLifetime.CloseAdmission();
            CancelOwnedOperations();
            await _operationLifetime.WaitForIdleAsync();
            await FramePreview.StopManualOperationsAndWaitAsync();
        }

        public void ResumeAfterFailedWindowClose()
        {
            _operationLifetime.ReopenAdmission();
            if (_windowClosePreflightActive)
            {
                _windowClosePreflightActive = false;
                ToolPanel.IsNavigationInProgress = _previousNavigationInProgress;
            }
        }

        // Eviction is allowed only for an idle workspace. Keep the cached
        // object and its editor alive if a write fails or work is still active.
        public bool TryPrepareForCacheEviction()
        {
            if (!_operationLifetime.TryCloseAdmissionWhenIdle())
                return false;
            try
            {
                PersistWorkspaceStateImmediate();
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[WorkspaceEviction] Save failed; retaining workspace: {ex}");
                _operationLifetime.ReopenAdmission();
                return false;
            }
        }

        public void PrepareForAppShutdown()
        {
            DetachOwnedEventHandlers();
            if (_operationLifetime.CloseAdmission())
                CancelOwnedOperations();
        }

        private void CancelOwnedOperations()
        {
            _autoRunCoordinator.Cancel();
            _exportCoordinator.Cancel();
            _sessionPlaybackCoordinator.CancelInitialization();
            CancelIssueTimeRefresh();
        }

        public void Dispose()
        {
            DetachOwnedEventHandlers();
            if (!_operationLifetime.RequestDispose(out bool disposeNow))
                return;

            CancelOwnedOperations();

            if (disposeNow)
                ScheduleOwnedResourceDispose();
        }
    }
}
