using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Support_Tool.Models;
using Support_Tool.Services;
using Toolkit.Shared.Configuration;

namespace Support_Tool.ViewModels;

// Distinct full-page states for the Install page's own load sequence - WinGet preparation used to
// share the same generic "Checking available applications..." spinner and the small footer's
// StatusMessage, which meant a WinGet repair (or its failure) showed up as confusing/inconsistent
// text in the wrong place, and a failed repair left an empty catalog with no clear explanation.
// Each state maps to one full-page visual in InstallPage.xaml; PrerequisiteFailed/LoadFailed both
// use the same centered failure panel with a Retry action, distinguished only by heading text.
// CatalogReady now covers the WHOLE time the grid is visible, including while apps are still being
// discovered incrementally (see IsPopulatingCatalog) - there is deliberately no separate
// "populating" full-page state, since the whole point is that the grid itself never blocks.
public enum InstallPageLoadState
{
    PreparingPrerequisite,
    LoadingCatalog,
    LoadFailed,
    CatalogReady,
}

// Plain display option for the browser profile selector - deliberately not a duplicate
// InstallableApp definition, just Name+WingetId sourced from the existing "Browsers" catalog
// category (see InstallPageViewModel.LoadProfileDataAsync). Moved here from the old
// SetupHomePageViewModel (external review - browser/preset selection now lives on Install, its
// canonical location, not Setup Home).
public sealed record BrowserOption(string Name, string WingetId)
{
    public override string ToString() => Name;
}

// Which half of the Install page is visible - this page covers both "install new applications"
// and "update applications already on the machine via winget" (external review: both are winget-
// driven and share the same underlying executor/progress machinery, so they live on one page
// behind a pill switch rather than as a separate sidebar entry - see InstallPage.xaml's own
// header). Install stays the page's default/initial tab always, including when Setup's own
// workflow auto-navigates here - nothing about SelectedTab changes that routing.
public enum InstallPageTab
{
    Install,
    Update,
}

// The Update tab's own load sequence - deliberately independent of InstallPageLoadState above
// (that one gates the whole page behind WinGet-prerequisite readiness; this one only ever runs
// once LoadAsync has already guaranteed that, see EnsureUpdateTabCheckedAsync).
public enum AppUpdateCheckState
{
    Checking,
    Ready,
    Failed,
}

// One row in the Update tab's grid - mirrors WindowsUpdatePageViewModel.UpdateRowViewModel's own
// StateText/PercentText shape for visual consistency, but is NOT that type: winget's own
// install/upgrade process reports one continuous 0-100 progress stream per package (see
// RealInstallExecutor), not WUA's distinct download-then-install phases, so reusing
// UpdateRowViewModel's UpdateState (built around that two-phase distinction) would be a semantic
// mismatch, not a genuine simplification.
public enum AppUpdateState
{
    Pending,
    Updating,
    Updated,
    Failed,
    AlreadyUpToDate,
}

public sealed class AppUpdateRowViewModel : ViewModelBase
{
    public AppUpdateRowViewModel(string name, string wingetId)
    {
        Name = name;
        WingetId = wingetId;
    }

    public string Name { get; }
    public string WingetId { get; }

    private AppUpdateState _state = AppUpdateState.Pending;
    public AppUpdateState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    private int? _percentComplete;
    public int? PercentComplete
    {
        get => _percentComplete;
        set
        {
            if (SetProperty(ref _percentComplete, value))
            {
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public string StateText => State switch
    {
        AppUpdateState.Updating => "Updating...",
        AppUpdateState.Updated => "Updated",
        AppUpdateState.Failed => "Failed",
        AppUpdateState.AlreadyUpToDate => "Already up to date",
        _ => "Pending...",
    };

    public string PercentText => PercentComplete is { } p ? $"{p}%" : "-";
}

public class InstallPageViewModel : ViewModelBase
{
    private readonly InstallCatalogService _catalog;
    private readonly WingetStatusChecker _statusChecker;
    private readonly InstallService _installService;
    private readonly AppIconCacheService _iconCache;
    private readonly WingetPrerequisiteService _wingetPrerequisite;
    private readonly ConfigService _configService;
    private readonly Logger _logger = new();
    private InstallPageLoadState _loadState = InstallPageLoadState.PreparingPrerequisite;
    private bool _isInstalling;
    private bool _isPopulatingCatalog;
    private string _statusMessage = "";
    private string _loadErrorHeading = "";
    private string? _loadErrorMessage;
    private string _prerequisiteDetailText = "";
    private int _totalItems;
    private int _completedItems;
    private string _currentItemName = "";
    private double _currentItemPercent;
    private string? _completionSummaryText;
    private bool _completionHasIssues;
    private IReadOnlyList<string> _completionFailureDetails = [];
    private InstallableApp? _pendingDefaultBrowser;
    private BrowserOption? _selectedBrowser;

    // Capped scrolling detail log for the "Preparing WinGet" panel - real streamed output from
    // WingetPrerequisiteService (its own "STAGE: ..." markers plus Repair-WinGetPackageManager's
    // cleaned verbose lines), not the coarse three-phase StatusMessage heading. Bounded so a long
    // repair can't grow this without limit; the complete output always still goes to Logger's own
    // Verbose.log regardless of what's kept here.
    private const int MaxPrerequisiteDetailLines = 100;
    private readonly List<string> _prerequisiteDetailLines = [];

    // Reentrancy guard - a second navigation while a load is still in flight awaits that same
    // in-progress attempt instead of starting a redundant/overlapping one. Same shape as
    // SettingsPageViewModel's fix for the identical class of bug - see its own remarks for why
    // _loadTask's lifecycle must be owned entirely by the LoadAsync wrapper, never cleared from
    // inside the inner load method itself (a synchronous-completion race otherwise latches a
    // stale, dead task in permanently).
    private Task? _loadTask;

    // Bumped on every LoadCoreAsync call - lets an in-flight discovery notice it has been
    // superseded (a Retry after a load failure) and stop mutating state on behalf of a load
    // nothing is showing anymore, same idea as InstalledItemsPageViewModel's own generation token.
    // Also guards the fire-and-forget background icon fetches spawned per item.
    private int _loadGeneration;

    // The most recently applied preset's desired WingetIds (see ApplyPresetSelection) - stays
    // active for the WHOLE REST of loading, not removed the moment one matching row appears. This
    // is deliberate: a single desired WingetId can legitimately match MORE than one catalog row
    // (e.g. Java 8's x86/x64 rows share one WingetId), and every one of those rows must be
    // selected regardless of which one happens to stream in first. An earlier version of this
    // logic dropped an ID from the pending set as soon as ANY already-loaded row matched it,
    // which meant a later-arriving row sharing that same ID (x64 arriving after x86 was already
    // selected) was silently never selected - fixed by never removing an ID here; only
    // _matchedPresetWingetIds (below) tracks per-ID match state, and both are cleared together
    // once nothing more can possibly stream in (see ReportUnmatchedPresetIdsAndClearTracking).
    private readonly HashSet<string> _activePresetWingetIds = new(StringComparer.OrdinalIgnoreCase);

    // Which of _activePresetWingetIds have matched at least one loaded row so far - used only to
    // report genuinely-unmatched IDs once loading finishes (or immediately, if the catalog was
    // already fully loaded when the preset was applied). Never used to decide whether to keep
    // selecting further rows for an ID - see _activePresetWingetIds's own remarks.
    private readonly HashSet<string> _matchedPresetWingetIds = new(StringComparer.OrdinalIgnoreCase);

    // True from the moment ApplyPresetSelection runs until tracking is cleared (see
    // ReportUnmatchedPresetIdsAndClearTracking) - NOT the same thing as "_activePresetWingetIds is
    // non-empty" (a degenerate zero-app preset must still deselect every future row, not silently
    // fall back to App.Preselected). While true, ApplyPendingSelectionTo explicitly selects OR
    // deselects every row that streams in, per ApplyPresetSelection's own "replaces the current
    // selection with exactly the desired set" contract - a later-arriving row with
    // App.Preselected=true that ISN'T part of the active preset must end up deselected, not left
    // selected by default. While false (no preset has been applied, or none is active right now),
    // a streaming row keeps its normal InstallableAppViewModel-constructor default from
    // App.Preselected untouched.
    private bool _isPresetActive;

    // Preset name -> config (Installer.SetupPresets), and category name -> every app's WingetId
    // currently in that category - both cached once per page load by LoadProfileDataAsync, from
    // the same fast/no-per-app-I/O catalog structure LoadCoreAsync already fetches (never a
    // second, duplicate catalog fetch - see LoadCoreAsync's own remarks). Lets ApplyPresetAsync
    // expand a preset's CategoryNames (e.g. "Game Launchers") immediately, even while this same
    // page is still incrementally checking individual apps' install status.
    private Dictionary<string, SetupPresetConfig> _presets = new();
    private Dictionary<string, List<string>> _wingetIdsByCategory = new(StringComparer.OrdinalIgnoreCase);

    // ---- Update tab state - independent of everything above, which is all Install-tab state.
    // Deliberately separate counters/flags rather than reusing the Install-tab ones (IsInstalling,
    // TotalItems, etc.) even though the shapes are similar - these are two genuinely independent
    // batches that happen to share the same page and the same underlying InstallService/
    // RealInstallExecutor, not one batch wearing two hats. ----
    private InstallPageTab _selectedTab = InstallPageTab.Install;
    private AppUpdateCheckState _updateCheckState = AppUpdateCheckState.Checking;
    private bool _hasCheckedForAppUpdates;
    private Task? _updateCheckTask;
    private string? _updateLoadErrorMessage;
    private bool _isUpdatingApps;
    private int _updateTotalItems;
    private int _updateCompletedItems;
    private string _updateCurrentItemName = "";
    private double _updateCurrentItemPercent;
    private string? _updateCompletionSummaryText;
    private bool _updateCompletionHasIssues;

    public InstallPageViewModel(
        InstallCatalogService catalog,
        WingetStatusChecker statusChecker,
        InstallService installService,
        AppIconCacheService iconCache,
        WingetPrerequisiteService wingetPrerequisite,
        ConfigService configService,
        SharedViewState viewState)
    {
        _catalog = catalog;
        _statusChecker = statusChecker;
        _installService = installService;
        _iconCache = iconCache;
        _wingetPrerequisite = wingetPrerequisite;
        _configService = configService;
        ViewState = viewState;

        InstallCommand = new AsyncRelayCommand(InstallAsync, () => SelectedCount > 0);
        OpenDefaultAppsCommand = new RelayCommand(OpenDefaultApps);
        RetryCommand = new AsyncRelayCommand(LoadAsync);
        ApplyStandardCommand = new AsyncRelayCommand(() => ApplyPresetAsync("SA Standard"));
        ApplyGamingCommand = new AsyncRelayCommand(() => ApplyPresetAsync("SA Gaming"));

        SelectInstallTabCommand = new RelayCommand(() => SelectedTab = InstallPageTab.Install);
        SelectUpdateTabCommand = new RelayCommand(() => SelectedTab = InstallPageTab.Update);
        CheckForAppUpdatesCommand = new AsyncRelayCommand(() => CheckForAppUpdatesAsync(forceRecheck: true));
        UpdateAllCommand = new AsyncRelayCommand(UpdateAllAsync, () => UpdateRows.Count > 0 && !IsUpdatingApps);
    }

    public SharedViewState ViewState { get; }
    public ObservableCollection<InstallCategoryViewModel> Categories { get; } = new();
    public AsyncRelayCommand InstallCommand { get; }
    public RelayCommand OpenDefaultAppsCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }

    // ---- Update tab public surface ----

    public RelayCommand SelectInstallTabCommand { get; }
    public RelayCommand SelectUpdateTabCommand { get; }
    public AsyncRelayCommand CheckForAppUpdatesCommand { get; }
    public AsyncRelayCommand UpdateAllCommand { get; }
    public ObservableCollection<AppUpdateRowViewModel> UpdateRows { get; } = new();

    public InstallPageTab SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (SetProperty(ref _selectedTab, value))
            {
                OnPropertyChanged(nameof(IsInstallTabActive));
                OnPropertyChanged(nameof(IsUpdateTabActive));
                OnPropertyChanged(nameof(IsInstallFooterVisible));

                if (value == InstallPageTab.Update)
                {
                    _ = EnsureUpdateTabCheckedAsync();
                }
            }
        }
    }

    public bool IsInstallTabActive => SelectedTab == InstallPageTab.Install;
    public bool IsUpdateTabActive => SelectedTab == InstallPageTab.Update;

    public bool IsCheckingForAppUpdates => _updateCheckState == AppUpdateCheckState.Checking;
    public bool IsAppUpdateCheckFailed => _updateCheckState == AppUpdateCheckState.Failed;

    // "Ready" covers both the empty ("everything up to date") and non-empty states - there is no
    // separate full-page state for zero results, same philosophy as InstallPageLoadState.CatalogReady
    // covering an empty catalog too. HasNoAppUpdates/HasAppUpdates below pick which inline panel
    // shows inside that one Ready state.
    public bool IsAppUpdateListReady => _updateCheckState == AppUpdateCheckState.Ready;
    public bool HasNoAppUpdates => IsAppUpdateListReady && UpdateRows.Count == 0;
    public bool HasAppUpdates => IsAppUpdateListReady && UpdateRows.Count > 0;
    public int UpdateAvailableCount => UpdateRows.Count;

    public string? UpdateLoadErrorMessage
    {
        get => _updateLoadErrorMessage;
        private set => SetProperty(ref _updateLoadErrorMessage, value);
    }

    public bool IsUpdatingApps
    {
        get => _isUpdatingApps;
        private set
        {
            if (SetProperty(ref _isUpdatingApps, value))
            {
                UpdateAllCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // Same honest-numerator/blended-percent shape as the Install tab's own
    // TotalItems/CompletedItems/CurrentItemPercent/InstallProgressPercent - see those for the full
    // rationale. Kept as its own independent set of counters rather than sharing the Install
    // tab's, since this is a genuinely separate batch (see this class's own field remarks above).
    public int UpdateTotalItems
    {
        get => _updateTotalItems;
        private set
        {
            if (SetProperty(ref _updateTotalItems, value))
            {
                OnPropertyChanged(nameof(UpdateProgressPercent));
                OnPropertyChanged(nameof(UpdateProgressText));
            }
        }
    }

    public int UpdateCompletedItems
    {
        get => _updateCompletedItems;
        private set
        {
            if (SetProperty(ref _updateCompletedItems, value))
            {
                OnPropertyChanged(nameof(UpdateProgressPercent));
                OnPropertyChanged(nameof(UpdateProgressText));
            }
        }
    }

    public string UpdateCurrentItemName
    {
        get => _updateCurrentItemName;
        private set
        {
            if (SetProperty(ref _updateCurrentItemName, value))
            {
                OnPropertyChanged(nameof(UpdateProgressText));
            }
        }
    }

    public double UpdateCurrentItemPercent
    {
        get => _updateCurrentItemPercent;
        private set
        {
            if (SetProperty(ref _updateCurrentItemPercent, value))
            {
                OnPropertyChanged(nameof(UpdateProgressPercent));
            }
        }
    }

    public double UpdateProgressPercent => UpdateTotalItems > 0
        ? (UpdateCompletedItems + UpdateCurrentItemPercent / 100.0) / UpdateTotalItems * 100.0
        : 0;

    public string UpdateProgressText
    {
        get
        {
            if (UpdateTotalItems <= 0)
            {
                return "";
            }

            return string.IsNullOrEmpty(UpdateCurrentItemName)
                ? $"{UpdateCompletedItems} of {UpdateTotalItems} complete"
                : $"Updating {UpdateCurrentItemName} - {UpdateCompletedItems} of {UpdateTotalItems} complete";
        }
    }

    public string? UpdateCompletionSummaryText
    {
        get => _updateCompletionSummaryText;
        private set
        {
            if (SetProperty(ref _updateCompletionSummaryText, value))
            {
                OnPropertyChanged(nameof(HasUpdateCompletionSummary));
            }
        }
    }

    public bool HasUpdateCompletionSummary => UpdateCompletionSummaryText is not null;

    public bool UpdateCompletionHasIssues
    {
        get => _updateCompletionHasIssues;
        private set => SetProperty(ref _updateCompletionHasIssues, value);
    }

    // Setup profiles (moved here from the old SetupHomePageViewModel - external review: browser/
    // SA Standard/SA Gaming selection belongs on Install, not Setup Home). Usable as soon as the
    // page's own catalog STRUCTURE is known (LoadProfileDataAsync runs before the incremental
    // per-app status loop begins), not gated behind the whole catalog finishing.
    public AsyncRelayCommand ApplyStandardCommand { get; }
    public AsyncRelayCommand ApplyGamingCommand { get; }

    public ObservableCollection<BrowserOption> BrowserOptions { get; } = new();

    public BrowserOption? SelectedBrowser
    {
        get => _selectedBrowser;
        set => SetProperty(ref _selectedBrowser, value);
    }

    // Means "successfully loaded" (WinGet prerequisite ready AND catalog enumerated), not merely
    // "a load was attempted" - a failed prerequisite check (broken/ancient WinGet) must not
    // permanently latch this true with an empty/false Categories collection, or a later
    // navigation would never retry. See LoadCoreAsync's own remarks.
    public bool HasLoaded { get; private set; }

    public int SelectedCount => Categories.SelectMany(c => c.Items).Count(x => x.IsSelected);

    public InstallPageLoadState LoadState
    {
        get => _loadState;
        private set
        {
            if (SetProperty(ref _loadState, value))
            {
                OnPropertyChanged(nameof(IsPreparingPrerequisite));
                OnPropertyChanged(nameof(IsLoadingCatalog));
                OnPropertyChanged(nameof(IsLoadFailed));
                OnPropertyChanged(nameof(IsCatalogReady));
                OnPropertyChanged(nameof(IsInstallFooterVisible));
            }
        }
    }

    public bool IsPreparingPrerequisite => LoadState == InstallPageLoadState.PreparingPrerequisite;
    public bool IsLoadingCatalog => LoadState == InstallPageLoadState.LoadingCatalog;
    public bool IsLoadFailed => LoadState == InstallPageLoadState.LoadFailed;
    public bool IsCatalogReady => LoadState == InstallPageLoadState.CatalogReady;

    // Gates the page's own footer (InstallPage.xaml, Grid.Row="3") - IsCatalogReady alone isn't
    // enough once this page has two tabs: it stays true regardless of which tab is selected, so
    // without this the Install tab's own footer (selection count, "Install Selected") would keep
    // showing while the technician is looking at the Update tab's grid.
    public bool IsInstallFooterVisible => IsCatalogReady && IsInstallTabActive;

    // True for the whole time apps are still streaming into an already-visible catalog grid - a
    // small non-blocking indicator (mirrors InstalledItemsPageViewModel's own DiscoveryStatusText
    // pattern), never a full-page state: already-added cards stay fully usable/selectable while
    // this is true.
    public bool IsPopulatingCatalog
    {
        get => _isPopulatingCatalog;
        private set
        {
            if (SetProperty(ref _isPopulatingCatalog, value))
            {
                OnPropertyChanged(nameof(CatalogPopulationStatusText));
            }
        }
    }

    public string CatalogPopulationStatusText => IsPopulatingCatalog
        ? $"Loading applications… {Categories.Sum(c => c.Items.Count)} found"
        : "";

    public bool IsInstalling
    {
        get => _isInstalling;
        private set => SetProperty(ref _isInstalling, value);
    }

    // Real batch progress - an honest numerator/denominator (the selected item count is known
    // up front and never changes mid-batch), not an animated/invented percentage. Fed by
    // InstallService's own InstallBatchProgress reports (see InstallAsync below); a failed item
    // still advances CompletedItems exactly like a succeeded one, so the batch always reaches
    // TotalItems once every selected item has been processed one way or another.
    public int TotalItems
    {
        get => _totalItems;
        private set
        {
            if (SetProperty(ref _totalItems, value))
            {
                OnPropertyChanged(nameof(InstallProgressPercent));
                OnPropertyChanged(nameof(InstallProgressText));
            }
        }
    }

    public int CompletedItems
    {
        get => _completedItems;
        private set
        {
            if (SetProperty(ref _completedItems, value))
            {
                OnPropertyChanged(nameof(InstallProgressPercent));
                OnPropertyChanged(nameof(InstallProgressText));
            }
        }
    }

    public string CurrentItemName
    {
        get => _currentItemName;
        private set
        {
            if (SetProperty(ref _currentItemName, value))
            {
                OnPropertyChanged(nameof(InstallProgressText));
            }
        }
    }

    // Real intra-item progress (0-100) for whichever item is currently running - fed by
    // InstallService's own InstallBatchProgress.CurrentItemPercent reports, which in turn come
    // from RealInstallExecutor's live winget parsing (or stay at 0 for Dry Run/an item with no
    // trustworthy signal yet). Reset to 0 at the start of every item (see the batchProgress
    // handler in InstallAsync below) so it never bleeds a finished item's value into the next one.
    public double CurrentItemPercent
    {
        get => _currentItemPercent;
        private set
        {
            if (SetProperty(ref _currentItemPercent, value))
            {
                OnPropertyChanged(nameof(InstallProgressPercent));
            }
        }
    }

    // 0-100 for a determinate ProgressBar (Minimum=0/Maximum=100) - blends the fully-completed
    // item count with however far the currently-running item has real progress into, so the bar
    // advances continuously (e.g. 5 done + current item 70% = 57%) instead of only moving once per
    // whole item. When Completed == Total (the batch's final report, CurrentItemPercent = 0 by
    // construction) this still lands exactly on 100 - the fractional term contributes nothing.
    public double InstallProgressPercent => TotalItems > 0
        ? (CompletedItems + CurrentItemPercent / 100.0) / TotalItems * 100.0
        : 0;

    // Compact text for both the page's own footer and the persistent cross-page Install footer -
    // e.g. "Installing Steam - 2 of 7 complete", or once the batch finishes, "7 of 7 complete".
    public string InstallProgressText
    {
        get
        {
            if (TotalItems <= 0)
            {
                return "";
            }

            return string.IsNullOrEmpty(CurrentItemName)
                ? $"{CompletedItems} of {TotalItems} complete"
                : $"Installing {CurrentItemName} - {CompletedItems} of {TotalItems} complete";
        }
    }

    // The footer's compact progress text during an actual install batch - unrelated to page-load
    // states above, which have their own dedicated full-page panels instead of sharing this.
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    // "WinGet could not be prepared" for a prerequisite failure, or a more generic heading for a
    // catalog-fetch failure that happens after WinGet was already confirmed ready.
    public string LoadErrorHeading
    {
        get => _loadErrorHeading;
        private set => SetProperty(ref _loadErrorHeading, value);
    }

    public string? LoadErrorMessage
    {
        get => _loadErrorMessage;
        private set => SetProperty(ref _loadErrorMessage, value);
    }

    // Read-only, newline-joined view of the last MaxPrerequisiteDetailLines detail lines - bound
    // directly to the "Preparing WinGet" panel's scrolling log.
    public string PrerequisiteDetailText
    {
        get => _prerequisiteDetailText;
        private set => SetProperty(ref _prerequisiteDetailText, value);
    }

    // Non-modal completion state for the last finished install batch (replaces the old
    // "Install Complete" popup - see InstallAsync/SetCompletionSummary). Null means "no batch has
    // completed yet since the page loaded" - the footer shows nothing extra in that case. Cleared
    // at the start of every new batch (ClearCompletionSummary), never accumulated across runs.
    public string? CompletionSummaryText
    {
        get => _completionSummaryText;
        private set
        {
            if (SetProperty(ref _completionSummaryText, value))
            {
                OnPropertyChanged(nameof(HasCompletionSummary));
            }
        }
    }

    // Drives the completion surface's own Visibility directly (external review fix - a real
    // Install page could show an empty green bar with a lone checkmark on first load, because the
    // XAML previously had a LOCAL Visibility binding on IsInstalling that silently overrode the
    // Style's own null-check DataTrigger - a locally-set property always wins over a Style
    // Setter/Trigger in WPF, so that DataTrigger never actually ran). A dedicated bool property
    // sidesteps that whole class of bug: XAML binds Visibility to this alone, no Style trigger
    // involved. True only once a real batch has actually finished; ClearCompletionSummary (called
    // at the START of every new batch, before IsInstalling flips true) already sets
    // CompletionSummaryText back to null first, so this naturally goes false for the whole
    // duration of the next batch too - no separate "is installing" check needed here.
    public bool HasCompletionSummary => CompletionSummaryText is not null;

    // Drives the summary's success/warning icon treatment - true when at least one item in the
    // last batch didn't succeed.
    public bool CompletionHasIssues
    {
        get => _completionHasIssues;
        private set => SetProperty(ref _completionHasIssues, value);
    }

    // One concise "<app> — <reason>" line per failed item from the last batch - shown in a small
    // expandable disclosure next to the summary line rather than a raw WinGet dump; empty when the
    // last batch had no failures.
    public IReadOnlyList<string> CompletionFailureDetails
    {
        get => _completionFailureDetails;
        private set => SetProperty(ref _completionFailureDetails, value);
    }

    // TODO.md: single-browser default-association assistant. Set only when the last batch
    // installed exactly one "Browsers"-category app and it succeeded (see
    // BrowserDefaultAssociationService.TryGetUnambiguousBrowser) - null otherwise, which hides
    // the inline banner. This drives ONLY a one-click shortcut to Settings; nothing in this
    // ViewModel (or anywhere else yet) configures the association itself - see
    // BrowserDefaultAssociationService's own remarks on why that's deliberately not implemented.
    public InstallableApp? PendingDefaultBrowser
    {
        get => _pendingDefaultBrowser;
        private set
        {
            if (SetProperty(ref _pendingDefaultBrowser, value))
            {
                OnPropertyChanged(nameof(HasPendingDefaultBrowser));
            }
        }
    }

    public bool HasPendingDefaultBrowser => PendingDefaultBrowser is not null;

    private void AppendPrerequisiteDetailLine(string line)
    {
        _prerequisiteDetailLines.Add(line);
        if (_prerequisiteDetailLines.Count > MaxPrerequisiteDetailLines)
        {
            _prerequisiteDetailLines.RemoveAt(0);
        }

        PrerequisiteDetailText = string.Join(Environment.NewLine, _prerequisiteDetailLines);
    }

    public async Task LoadAsync()
    {
        if (HasLoaded)
        {
            return;
        }

        var task = _loadTask;
        if (task is null)
        {
            task = LoadCoreAsync();
            _loadTask = task;
        }

        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_loadTask, task))
            {
                _loadTask = null;
            }
        }
    }

    // Called by Setup Home (SetupHomePageViewModel) when a technician applies "SA Standard" /
    // "SA Gaming" (plus whichever browser they picked) - replaces the current selection with
    // exactly the given set of WingetIds, keyed by stable app identity so it works correctly
    // regardless of whether this page has finished loading:
    //   - already-loaded rows: selected/deselected immediately, matched purely by WingetId (a
    //     shared WingetId, e.g. Java 8 x86/x64, selects every row that carries it - intentional).
    //   - not yet loaded: every desired ID stays ACTIVE for the rest of loading (not just until
    //     the first match - see _activePresetWingetIds's own remarks) and is applied to every
    //     matching row as it streams in from LoadCoreAsync (see ApplyPendingSelectionTo).
    //   - never appears at all: logged once nothing more is coming (immediately here if the
    //     catalog has already finished loading; otherwise once LoadCoreAsync itself finishes).
    // Deliberately does not introduce a second catalog model - this only ever mutates the same
    // InstallableAppViewModel instances Categories already owns.
    public void ApplyPresetSelection(IReadOnlyCollection<string> wingetIds)
    {
        var idSet = new HashSet<string>(wingetIds, StringComparer.OrdinalIgnoreCase);
        _activePresetWingetIds.Clear();
        _activePresetWingetIds.UnionWith(idSet);
        _matchedPresetWingetIds.Clear();
        _isPresetActive = true;

        foreach (var item in Categories.SelectMany(c => c.Items))
        {
            var matches = idSet.Contains(item.App.WingetId);
            item.IsSelected = matches;
            if (matches)
            {
                _matchedPresetWingetIds.Add(item.App.WingetId);
            }
        }

        // Nothing will stream in later to resolve any leftovers if loading has already finished -
        // report now instead of waiting for a load that isn't coming.
        if (HasLoaded)
        {
            ReportUnmatchedPresetIdsAndClearTracking();
        }

        NotifySelectionChanged();
    }

    // Called for every row as it streams in from LoadCoreAsync. While a preset is active
    // (_isPresetActive), it explicitly SELECTS OR DESELECTS every row - not just the ones that
    // match - so a future row with App.Preselected=true that ISN'T part of the active preset
    // can't sneak in selected just because nothing here touched it. Outside of an active preset,
    // a row keeps the normal config-driven default InstallableAppViewModel's own constructor
    // already applied from App.Preselected - this method does nothing in that case.
    private void ApplyPendingSelectionTo(InstallableAppViewModel vm)
    {
        if (!_isPresetActive)
        {
            return;
        }

        var matches = _activePresetWingetIds.Contains(vm.App.WingetId);
        vm.IsSelected = matches;
        if (matches)
        {
            _matchedPresetWingetIds.Add(vm.App.WingetId);
        }
    }

    // Reports any active preset WingetIds that matched ZERO catalog rows, then clears ALL preset
    // tracking state (including _isPresetActive) - called once discovery genuinely has nothing
    // left to offer (end of LoadCoreAsync, or immediately from ApplyPresetSelection when the
    // catalog was already fully loaded). An ID that already matched at least one row is never
    // reported here even if more of that same ID could theoretically still be pending - matching
    // once is sufficient proof it exists in the catalog. Always clears every field, even for a
    // degenerate zero-ID preset, so no stale state survives past the load it applied to.
    private void ReportUnmatchedPresetIdsAndClearTracking()
    {
        if (_activePresetWingetIds.Count > 0)
        {
            var unmatched = _activePresetWingetIds
                .Except(_matchedPresetWingetIds, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (unmatched.Count > 0)
            {
                _logger.Warn($"Setup preset referenced WingetId(s) not found in the Install catalog: {string.Join(", ", unmatched)}");
            }
        }

        _activePresetWingetIds.Clear();
        _matchedPresetWingetIds.Clear();
        _isPresetActive = false;
    }

    // Populates the browser profile options and the SetupPresets/category->WingetIds maps used to
    // expand a preset's CategoryNames - all from the SAME catalog structure LoadCoreAsync itself
    // received (never a second catalog fetch, per this pass's own requirement). Runs BEFORE the
    // incremental per-app status loop, so profile controls are immediately usable as soon as the
    // page is visible, not gated behind the whole catalog finishing.
    //
    // Phase 5, external review: the profile cards' own description text is now static UI copy in
    // InstallPage.xaml ("Firefox, Java 8, Spotify, VLC" / "Standard + Discord + game launchers"),
    // not computed here - this method no longer builds a names-by-WingetId lookup or any
    // description string. BrowserOptions/SelectedBrowser are still populated (the top browser-
    // selector UI is gone, but ApplyPresetAsync's own browser merge still needs a resolved
    // SelectedBrowser, with the exact same Firefox-default/catalog-fallback behavior as before).
    private async Task LoadProfileDataAsync(List<InstallCategory> categories)
    {
        try
        {
            // Retry-safe (external review): a Retry after an earlier failed load must not
            // duplicate browser entries or leave a stale preset/category map behind - clear
            // everything this method owns before repopulating, rather than only ever appending.
            BrowserOptions.Clear();
            SelectedBrowser = null;
            _presets = new Dictionary<string, SetupPresetConfig>();
            _wingetIdsByCategory = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            var browsers = categories.FirstOrDefault(c => c.Name.Equals("Browsers", StringComparison.OrdinalIgnoreCase));
            if (browsers is not null)
            {
                foreach (var app in browsers.Apps)
                {
                    BrowserOptions.Add(new BrowserOption(app.Name, app.WingetId));
                }
            }

            // Firefox default, per the store's stated preference - falls back to whatever the
            // catalog's own first Browsers entry is if Firefox isn't present, rather than leaving
            // nothing selected.
            SelectedBrowser =
                BrowserOptions.FirstOrDefault(b => b.WingetId.Equals("Mozilla.Firefox", StringComparison.OrdinalIgnoreCase))
                ?? BrowserOptions.FirstOrDefault();

            var config = await _configService.LoadAsync();
            _presets = config.Installer.SetupPresets;

            _wingetIdsByCategory = categories.ToDictionary(
                c => c.Name,
                c => c.Apps.Select(a => a.WingetId).ToList(),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to load Install setup profiles: {ex.Message}");
        }
    }

    // Applies a Setup profile (SA Standard/SA Gaming) directly to this same page's own selection -
    // moved here from the old SetupHomePageViewModel (external review). No navigation needed
    // anymore: the technician is already looking at Install when they click one of these, so
    // there's no second page to route to.
    private async Task ApplyPresetAsync(string presetName)
    {
        var selection = new List<string>();

        if (_presets.TryGetValue(presetName, out var preset))
        {
            selection.AddRange(preset.WingetIds);

            foreach (var categoryName in preset.CategoryNames)
            {
                if (_wingetIdsByCategory.TryGetValue(categoryName, out var categoryWingetIds))
                {
                    selection.AddRange(categoryWingetIds);
                }
                else
                {
                    _logger.Warn($"Install profile: preset '{presetName}' references category '{categoryName}', which was not found in the Install catalog.");
                }
            }
        }

        if (selection.Count == 0)
        {
            _logger.Warn($"Install profile: preset '{presetName}' has no configured apps.");
        }

        // The browser is merged in here rather than baked into the preset config itself - the
        // technician's own selector choice always wins, and the preset stays purely about the
        // rest of the package (see SetupPresetConfig's own remarks).
        if (SelectedBrowser is not null)
        {
            selection.Add(SelectedBrowser.WingetId);
        }

        ApplyPresetSelection(selection);
        await Task.CompletedTask;
    }

    private async Task LoadCoreAsync()
    {
        var generation = ++_loadGeneration;

        LoadState = InstallPageLoadState.PreparingPrerequisite;
        LoadErrorMessage = null;
        _prerequisiteDetailLines.Clear();
        PrerequisiteDetailText = "";

        foreach (var category in Categories)
            foreach (var item in category.Items)
                item.PropertyChanged -= OnItemPropertyChanged;
        Categories.Clear();

        try
        {
            // WinGet readiness is established BEFORE any catalog/status enumeration - the status
            // snapshot itself shells out to `winget list ... --disable-interactivity`, so running
            // it against a missing/ancient/crashing WinGet would either throw or (worse) quietly
            // report every single app as NotInstalled, which is indistinguishable from "genuinely
            // not installed" to the technician. allowRepair is gated on the actual execution mode
            // (not a #if DEBUG check) - a DEBUG tester who has explicitly toggled Live mode gets
            // real repair, but DEBUG Dry Run never mutates WinGet as a side effect of opening this
            // page.
            var progress = new Progress<string>(msg => StatusMessage = msg);
            var detailProgress = new Progress<string>(AppendPrerequisiteDetailLine);
            var readiness = await _wingetPrerequisite.EnsureReadyAsync(ViewState.IsLiveMode, ViewState, _logger, progress, detailProgress);

            if (generation != _loadGeneration)
            {
                return;
            }

            if (!readiness.IsReady)
            {
                // Stop cleanly - HasLoaded stays false (never set true above), so a later
                // navigation/Retry to this page retries from scratch rather than being
                // permanently blocked, and Categories stays empty rather than filling with false
                // NotInstalled states caused by a broken WinGet. No footer, no app cards - the
                // dedicated failure panel is the only thing shown.
                LoadErrorHeading = "WinGet could not be prepared";
                LoadErrorMessage = readiness.ErrorMessage ?? "WinGet could not be prepared. Please investigate manually.";
                LoadState = InstallPageLoadState.LoadFailed;
                _logger.Error($"Install page load aborted: WinGet is not ready. {LoadErrorMessage}");
                return;
            }

            // ONE catalog structure fetch, reused for both the profile data (browsers/presets/
            // categories) below AND the incremental per-app streaming loop further down - never a
            // second, duplicate fetch (this pass's own explicit requirement).
            var categories = await _catalog.GetCatalogAsync();

            if (generation != _loadGeneration)
            {
                return;
            }

            // ONE installed-package snapshot for the WHOLE catalog - replaces the old design of
            // one `winget list --id <id>` process PER app, which is what made cards appear one at
            // a time, several seconds apart, on a catalog of any real size (external review,
            // real-hardware testing). Every app's status below is now a synchronous dictionary
            // lookup against this single snapshot, not a fresh process spawn.
            //
            // Fetched BEFORE flipping to CatalogReady/populating profile data or any app cards -
            // external review, correction: if this single snapshot can't be trusted (winget
            // failed, or its output couldn't be structurally parsed), the WHOLE load must fail
            // visibly instead of ever showing a catalog whose every card would otherwise silently
            // read as "Not installed." Never manufacture NotInstalled states from a failed/
            // unparseable snapshot.
            WingetInstalledSnapshot snapshot;
            try
            {
                snapshot = await _statusChecker.GetInstalledSnapshotAsync();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WingetSnapshotException ex)
            {
                if (generation != _loadGeneration)
                {
                    return;
                }

                LoadErrorHeading = "Could not check installed applications";
                LoadErrorMessage = ex.Message;
                LoadState = InstallPageLoadState.LoadFailed;
                _logger.Error($"Install page load aborted: WinGet installed-package snapshot could not be trusted. {ex.Message}");
                return;
            }

            if (generation != _loadGeneration)
            {
                return;
            }

            // The grid itself becomes visible immediately here - categories/items stream in below
            // one at a time rather than the technician staring at a blocking full-page spinner for
            // the whole catalog scan. IsPopulatingCatalog drives a small non-blocking indicator
            // only, never a full-page state.
            LoadState = InstallPageLoadState.CatalogReady;
            IsPopulatingCatalog = true;
            StatusMessage = "";

            await LoadProfileDataAsync(categories);

            if (generation != _loadGeneration)
            {
                return;
            }

            foreach (var category in categories)
            {
                if (generation != _loadGeneration)
                {
                    return;
                }

                InstallCategoryViewModel? categoryVm = null;
                var categoryAdded = false;

                foreach (var app in category.Apps)
                {
                    if (generation != _loadGeneration)
                    {
                        return;
                    }

                    var state = snapshot.GetState(app.WingetId);

                    // Cache-only, synchronous - never blocks this card's own appearance on a
                    // network round-trip. A genuine cache miss is fetched in the background below
                    // and applied to this exact instance once/if it resolves.
                    var cachedIconPath = _iconCache.TryGetCachedIconPath(app.WingetId);
                    var vm = new InstallableAppViewModel(app, state, cachedIconPath);
                    vm.PropertyChanged += OnItemPropertyChanged;
                    ApplyPendingSelectionTo(vm);

                    categoryVm ??= new InstallCategoryViewModel(category.Name, [], category.ShowSelectAll);
                    if (!categoryAdded)
                    {
                        Categories.Add(categoryVm);
                        categoryAdded = true;
                    }

                    categoryVm.AddItem(vm);
                    OnPropertyChanged(nameof(CatalogPopulationStatusText));
                    NotifySelectionChanged();

                    if (cachedIconPath is null && !string.IsNullOrWhiteSpace(app.Link))
                    {
                        _ = FetchIconInBackgroundAsync(vm, app.WingetId, app.Link, app.Name, generation);
                    }
                }
            }

            if (generation != _loadGeneration)
            {
                return;
            }

            ReportUnmatchedPresetIdsAndClearTracking();

            HasLoaded = true;
            IsPopulatingCatalog = false;
            StatusMessage = "";
        }
        catch (Exception ex)
        {
            if (generation != _loadGeneration)
            {
                return;
            }

            LoadErrorHeading = "Could not load applications";
            LoadErrorMessage = ex.Message;
            LoadState = InstallPageLoadState.LoadFailed;
            IsPopulatingCatalog = false;
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                NotifySelectionChanged();
            }
        }
    }

    // Fire-and-forget from the discovery loop above - a genuine icon-cache miss fetches over the
    // network (AppIconCacheService.GetOrFetchIconPathAsync), which must never block that item's
    // own card from appearing. Runs to completion independently of the loop that spawned it;
    // guarded by the same generation token so a superseded load's stray fetch can't mutate a VM
    // instance a newer load has already discarded.
    private async Task FetchIconInBackgroundAsync(InstallableAppViewModel vm, string wingetId, string link, string name, int generation)
    {
        string? path;
        try
        {
            path = await _iconCache.GetOrFetchIconPathAsync(wingetId, link);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to fetch icon for '{name}': {ex.Message}");
            return;
        }

        if (path is null)
        {
            return;
        }

        // BitmapImage construction/property assignment needs to happen on the UI thread this
        // ViewModel's bound controls live on - GetOrFetchIconPathAsync's own await can resume on a
        // thread-pool thread.
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (generation == _loadGeneration)
            {
                vm.Icon = InstallableAppViewModel.ToImageSource(path);
            }
        });
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstallableAppViewModel.IsSelected))
            NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        InstallCommand.RaiseCanExecuteChanged();
    }

    private async Task InstallAsync()
    {
        var selected = Categories
            .SelectMany(c => c.Items)
            .Where(x => x.IsSelected)
            .ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show(
                "No applications are selected.",
                "Nothing Selected",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // No confirmation dialog - clicking "Install Selected" begins immediately in both LIVE
        // and Dry Run, in the same direct-action way for both. The page/button itself already
        // communicates what the action does; a second "are you sure?" prompt was redundant.
        if (ViewState.IsLiveMode)
        {
            // Defense-in-depth: WinGet could in principle have been damaged/removed between page
            // load and this click. A cheap re-check is enough when it still passes (no repair run
            // twice for nothing); only if it no longer passes does this repair again, verify, and
            // only then let the batch proceed - keeping the actual RealInstallExecutor responsible
            // for exactly one package invocation each, never duplicating prerequisite logic there.
            if (!await _wingetPrerequisite.QuickCheckAsync(_logger))
            {
                StatusMessage = "Repairing WinGet...";
                var repairProgress = new Progress<string>(msg => StatusMessage = msg);
                var readiness = await _wingetPrerequisite.EnsureReadyAsync(allowRepair: true, ViewState, _logger, repairProgress);
                StatusMessage = "";

                if (!readiness.IsReady)
                {
                    MessageBox.Show(
                        $"WinGet could not be prepared for installing:\n\n{readiness.ErrorMessage}",
                        "WinGet Not Ready",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }
            }
        }

        // Starting a new batch always replaces whatever completion summary the previous one left
        // behind - never stacks/accumulates across runs, and (via HasCompletionSummary) hides the
        // completion surface for the whole duration of this batch too.
        ClearCompletionSummary();

        IsInstalling = true;
        TotalItems = selected.Count;
        CompletedItems = 0;
        CurrentItemName = "";
        CurrentItemPercent = 0;
        var progress = new Progress<string>(msg => StatusMessage = msg);
        var batchProgress = new Progress<InstallBatchProgress>(p =>
        {
            CompletedItems = p.Completed;
            TotalItems = p.Total;
            CurrentItemName = p.CurrentItemName;
            CurrentItemPercent = p.CurrentItemPercent;
        });

        List<InstallResult> results;
        try
        {
            results = await _installService.InstallAsync(
                selected.Select(x => (x.App, x.State)), ViewState.ExecutionMode, progress, batchProgress);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Install operation failed unexpectedly:\n{ex.Message}",
                "Install Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            StatusMessage = "";
            return;
        }
        finally
        {
            IsInstalling = false;
        }

        StatusMessage = "";

        // Targeted refresh only - never a full "HasLoaded=false; await LoadAsync()" reload. Only
        // the apps that actually participated in this batch get their status re-checked, mutating
        // their EXISTING InstallableAppViewModel instances in place; every other card, the
        // category structure, icons, and scroll position are all left completely undisturbed.
        await RefreshParticipantsAfterBatchAsync(selected, results);

        // Inline, non-modal completion state - no "Install Complete" popup.
        SetCompletionSummary(results);

        // TODO.md single-browser default-association assistant - detection only, see
        // BrowserDefaultAssociationService's own remarks. Same "Browsers" category lookup
        // LoadProfileDataAsync already uses, just against Categories (this ViewModel's own
        // collection) instead of the raw catalog list that method works from.
        var browsersCategory = Categories.FirstOrDefault(c => c.Name.Equals("Browsers", StringComparison.OrdinalIgnoreCase));
        PendingDefaultBrowser = browsersCategory is null
            ? null
            : BrowserDefaultAssociationService.TryGetUnambiguousBrowser(browsersCategory.Items.ToList(), selected, results);
    }

    // Opens Windows' own Default Apps settings page - never configures anything itself. See
    // PendingDefaultBrowser/BrowserDefaultAssociationService's own remarks on why automatic
    // configuration isn't implemented.
    private void OpenDefaultApps()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:defaultapps")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to open ms-settings:defaultapps: {ex.Message}");
        }
    }

    private async Task RefreshParticipantsAfterBatchAsync(List<InstallableAppViewModel> participants, List<InstallResult> results)
    {
        if (results.Count == 0 || results[0].Status == InstallOutcome.DryRun)
        {
            // Nothing on the machine actually changed during a Dry Run - re-checking winget would
            // just waste time and can never disagree with what's already shown.
            return;
        }

        // ONE snapshot for the whole batch, not one `winget list` process per participating app -
        // same performance fix as the initial catalog load (external review). Only the rows that
        // were actually part of this batch are updated from it; every other card is untouched.
        //
        // A failed/untrustworthy snapshot here must NOT flip every participant to NotInstalled -
        // external review, correction: leave each participant's existing State exactly as it was
        // before this batch ran, log a warning, and still fall through to deselect any genuinely
        // Succeeded item below (that decision comes from `results`, which is independent of this
        // snapshot and already known-good).
        WingetInstalledSnapshot? snapshot = null;
        try
        {
            snapshot = await _statusChecker.GetInstalledSnapshotAsync();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WingetSnapshotException ex)
        {
            _logger.Warn($"Post-install status refresh could not be trusted, leaving existing participant states unchanged: {ex.Message}");
        }

        for (var i = 0; i < participants.Count; i++)
        {
            var vm = participants[i];

            // Matched positionally, not by WingetId - InstallService.InstallAsync reports exactly
            // one result per input item in the same order it received them, and two catalog rows
            // may legitimately share one WingetId (e.g. Java 8 x86/x64), which a WingetId-keyed
            // lookup could not disambiguate.
            var succeeded = i < results.Count && results[i].Status is InstallOutcome.Succeeded or InstallOutcome.AlreadyUpToDate;

            if (snapshot is not null)
            {
                vm.State = snapshot.GetState(vm.App.WingetId);
            }

            // Succeeded -> deselect (job done, matches the row's own now-current state). Failed ->
            // keep selected so retrying is one more click on the same button, no need to re-find
            // and re-check the item first.
            if (succeeded)
            {
                vm.IsSelected = false;
            }
        }

        NotifySelectionChanged();
    }

    private void SetCompletionSummary(List<InstallResult> results)
    {
        if (results.Count == 0)
        {
            return;
        }

        if (results[0].Status == InstallOutcome.DryRun)
        {
            CompletionSummaryText = $"Dry run complete — {results.Count} simulated.";
            CompletionHasIssues = false;
            CompletionFailureDetails = [];
            return;
        }

        var succeededCount = results.Count(r => r.Status == InstallOutcome.Succeeded);
        var alreadyUpToDateCount = results.Count(r => r.Status == InstallOutcome.AlreadyUpToDate);
        var failed = results.Where(r => r.Status != InstallOutcome.Succeeded && r.Status != InstallOutcome.AlreadyUpToDate).ToList();

        var alreadyUpToDateSuffix = alreadyUpToDateCount > 0 ? $" · {alreadyUpToDateCount} already up to date" : "";
        CompletionSummaryText = failed.Count == 0
            ? $"{succeededCount} application{(succeededCount == 1 ? "" : "s")} installed/updated.{alreadyUpToDateSuffix}"
            : $"{succeededCount} installed/updated{alreadyUpToDateSuffix} · {failed.Count} failed";
        CompletionHasIssues = failed.Count > 0;
        CompletionFailureDetails = failed
            .Select(r => $"{r.App.Name} — {r.ErrorMessage ?? "Unknown error"}")
            .ToList();
    }

    private void ClearCompletionSummary()
    {
        CompletionSummaryText = null;
        CompletionHasIssues = false;
        CompletionFailureDetails = [];
        PendingDefaultBrowser = null;
    }

    // ================================================================================
    // Update tab
    // ================================================================================

    // Called the first time SelectedTab becomes Update. First piggybacks on the SAME LoadAsync
    // this page's Install tab already uses - WinGet prerequisite readiness (repair if needed) is
    // a page-wide concern, not an Install-tab-specific one, and LoadAsync is already safe to call
    // more than once (HasLoaded guard) and already safe to call concurrently with itself (the
    // _loadTask reentrancy guard) - no second copy of that readiness dance is written here. Only
    // once that succeeds does the actual winget-upgradeable-apps check run.
    private async Task EnsureUpdateTabCheckedAsync()
    {
        await LoadAsync();

        if (!_hasCheckedForAppUpdates)
        {
            await CheckForAppUpdatesAsync(forceRecheck: false);
        }
    }

    // forceRecheck distinguishes the lazy first-check (EnsureUpdateTabCheckedAsync, skipped if
    // already done once) from the technician's own explicit "Check again"/Retry click
    // (CheckForAppUpdatesCommand), which must always re-run regardless of _hasCheckedForAppUpdates.
    // Same reentrancy shape as LoadCoreAsync's own _loadTask/generation guard, scaled down - a
    // second concurrent call (tab-switch spam, or Retry clicked twice) awaits the same in-flight
    // attempt rather than starting a redundant overlapping winget process.
    private async Task CheckForAppUpdatesAsync(bool forceRecheck)
    {
        if (!forceRecheck && _hasCheckedForAppUpdates)
        {
            return;
        }

        var task = _updateCheckTask;
        if (task is null)
        {
            task = CheckForAppUpdatesCoreAsync();
            _updateCheckTask = task;
        }

        try
        {
            await task;
        }
        finally
        {
            if (ReferenceEquals(_updateCheckTask, task))
            {
                _updateCheckTask = null;
            }
        }
    }

    private async Task CheckForAppUpdatesCoreAsync()
    {
        _updateCheckState = AppUpdateCheckState.Checking;
        OnPropertyChanged(nameof(IsCheckingForAppUpdates));
        OnPropertyChanged(nameof(IsAppUpdateCheckFailed));
        OnPropertyChanged(nameof(IsAppUpdateListReady));
        OnPropertyChanged(nameof(HasNoAppUpdates));
        OnPropertyChanged(nameof(HasAppUpdates));
        UpdateLoadErrorMessage = null;
        UpdateRows.Clear();

        try
        {
            var upgradeable = await _statusChecker.GetUpgradeableAppsAsync();

            foreach (var app in upgradeable)
            {
                UpdateRows.Add(new AppUpdateRowViewModel(app.Name, app.WingetId));
            }

            _hasCheckedForAppUpdates = true;
            _updateCheckState = AppUpdateCheckState.Ready;
        }
        catch (WingetSnapshotException ex)
        {
            UpdateLoadErrorMessage = ex.Message;
            _updateCheckState = AppUpdateCheckState.Failed;
            _logger.Error($"Checking for application updates failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            UpdateLoadErrorMessage = ex.Message;
            _updateCheckState = AppUpdateCheckState.Failed;
            _logger.Error($"Checking for application updates failed unexpectedly: {ex.Message}");
        }

        OnPropertyChanged(nameof(IsCheckingForAppUpdates));
        OnPropertyChanged(nameof(IsAppUpdateCheckFailed));
        OnPropertyChanged(nameof(IsAppUpdateListReady));
        OnPropertyChanged(nameof(HasNoAppUpdates));
        OnPropertyChanged(nameof(HasAppUpdates));
        OnPropertyChanged(nameof(UpdateAvailableCount));
        UpdateAllCommand.RaiseCanExecuteChanged();
    }

    private async Task UpdateAllAsync()
    {
        if (UpdateRows.Count == 0)
        {
            return;
        }

        // Same defense-in-depth re-check InstallAsync already does immediately before its own
        // real batch call - WinGet could in principle have been damaged/removed between this tab's
        // own check and this click, and the Install tab's LoadAsync-time check is no guarantee by
        // itself this long after the fact.
        if (ViewState.IsLiveMode)
        {
            if (!await _wingetPrerequisite.QuickCheckAsync(_logger))
            {
                var repairProgress = new Progress<string>(_ => { });
                var readiness = await _wingetPrerequisite.EnsureReadyAsync(allowRepair: true, ViewState, _logger, repairProgress);

                if (!readiness.IsReady)
                {
                    MessageBox.Show(
                        $"WinGet could not be prepared for updating applications:\n\n{readiness.ErrorMessage}",
                        "WinGet Not Ready",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }
            }
        }

        UpdateCompletionSummaryText = null;
        UpdateCompletionHasIssues = false;

        IsUpdatingApps = true;
        var rows = UpdateRows.ToList();
        UpdateTotalItems = rows.Count;
        UpdateCompletedItems = 0;
        UpdateCurrentItemName = "";
        UpdateCurrentItemPercent = 0;

        foreach (var row in rows)
        {
            row.State = AppUpdateState.Pending;
            row.PercentComplete = null;
        }

        var batchProgress = new Progress<InstallBatchProgress>(p =>
        {
            UpdateCompletedItems = p.Completed;
            UpdateTotalItems = p.Total;
            UpdateCurrentItemName = p.CurrentItemName;
            UpdateCurrentItemPercent = p.CurrentItemPercent;

            if (p.Completed < rows.Count)
            {
                rows[p.Completed].State = AppUpdateState.Updating;
                rows[p.Completed].PercentComplete = p.CurrentItemPercent > 0 ? (int)p.CurrentItemPercent : null;
            }
        });

        List<InstallResult> results;
        try
        {
            var items = rows.Select(r => (
                App: new InstallableApp { Name = r.Name, WingetId = r.WingetId },
                State: AppInstallState.UpdateAvailable));

            results = await _installService.InstallAsync(items, ViewState.ExecutionMode, batchProgress: batchProgress);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Update operation failed unexpectedly:\n{ex.Message}",
                "Update Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            IsUpdatingApps = false;
            return;
        }

        // Final authoritative pass - settles every row on its real outcome instead of whatever
        // transient "Updating..." state the live batchProgress callback last left it in. Matched
        // positionally, same convention RefreshParticipantsAfterBatchAsync already uses for the
        // Install tab: InstallService.InstallAsync reports exactly one result per input item, in
        // the same order it received them.
        for (var i = 0; i < rows.Count && i < results.Count; i++)
        {
            rows[i].State = results[i].Status switch
            {
                InstallOutcome.Succeeded => AppUpdateState.Updated,
                InstallOutcome.AlreadyUpToDate => AppUpdateState.AlreadyUpToDate,
                _ => AppUpdateState.Failed,
            };
            rows[i].PercentComplete = rows[i].State is AppUpdateState.Updated or AppUpdateState.AlreadyUpToDate ? 100 : null;
        }

        IsUpdatingApps = false;

        var succeededCount = results.Count(r => r.Status == InstallOutcome.Succeeded);
        var alreadyUpToDateCount = results.Count(r => r.Status == InstallOutcome.AlreadyUpToDate);
        var failedCount = results.Count - succeededCount - alreadyUpToDateCount;

        var alreadyUpToDateSuffix = alreadyUpToDateCount > 0 ? $" · {alreadyUpToDateCount} already up to date" : "";
        UpdateCompletionSummaryText = failedCount == 0
            ? $"{succeededCount} application{(succeededCount == 1 ? "" : "s")} updated.{alreadyUpToDateSuffix}"
            : $"{succeededCount} updated{alreadyUpToDateSuffix} · {failedCount} failed";
        UpdateCompletionHasIssues = failedCount > 0;

        // Updated rows are done; failed ones stay in the list exactly as they are (still showing
        // "Failed") so retrying is just clicking "Update All" again, no need to re-check first.
    }
}
