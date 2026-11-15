using Support_Tool.Models;
using Support_Tool.ViewModels;
using Toolkit.Shared.Configuration;

namespace Support_Tool.Services;

// TODO.md: "if installing only one browser, automatically set it as the default ... if
// possible." Detection-only - this does NOT configure any default association itself. Windows
// 10/11's UserChoice Protection Driver (UCPD.sys) blocks essentially every software-driven way to
// change an existing user profile's default browser, and the one documented mechanism that might
// coexist with it (the Windows 11 22H2+ DefaultAssociationsConfiguration policy's
// Suggested/Version "apply once" semantics) still needs a real-VM feasibility experiment - on
// unmanaged Windows Home AND Pro, with a device already at its normal factory-default association
// - before any write-path is attempted, plus a cleanup design that doesn't depend on Toolkit ever
// running again (a technician finishing setup and removing Toolkit afterward is a normal, expected
// outcome, not an edge case). None of that exists yet. What ships here is only: detect the
// unambiguous single-browser case, so the UI can offer a one-click, honestly-labeled shortcut to
// Settings instead of leaving the customer to find it themselves.
internal static class BrowserDefaultAssociationService
{
    // selected/results are already positionally matched - the same convention
    // InstallPageViewModel.RefreshParticipantsAfterBatchAsync relies on (InstallService.InstallAsync
    // reports exactly one result per input item, in the same order it received them). Returns null
    // whenever the batch's browser outcome is ambiguous (zero, or two or more, browsers
    // succeeded) - never guesses which one the customer would have wanted.
    public static InstallableApp? TryGetUnambiguousBrowser(
        IReadOnlyList<InstallableAppViewModel> browserCategoryItems,
        IReadOnlyList<InstallableAppViewModel> selected,
        IReadOnlyList<InstallResult> results)
    {
        var browserWingetIds = browserCategoryItems
            .Select(i => i.App.WingetId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        InstallableApp? match = null;

        for (var i = 0; i < selected.Count && i < results.Count; i++)
        {
            if (results[i].Status != InstallOutcome.Succeeded
                || !browserWingetIds.Contains(selected[i].App.WingetId))
            {
                continue;
            }

            if (match is not null)
            {
                // A second qualifying browser - ambiguous, never guess.
                return null;
            }

            match = selected[i].App;
        }

        return match;
    }
}
