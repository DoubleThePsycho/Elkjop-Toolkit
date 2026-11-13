namespace Support_Tool.Models;

public enum InstallOutcome
{
    DryRun,
    Succeeded,
    Failed,
    Cancelled,

    // winget's own "upgrade" command found nothing applicable to do - not a failure. Reached in
    // particular by the Java 8 x86/x64 shared-WingetId case (see WingetInstalledSnapshot/
    // InstallableApp.Architecture's own remarks): winget `list` can only report ONE
    // update-available state per WingetId, so both architecture rows get queued as an upgrade
    // even when only one of them genuinely needs it - the other then legitimately has nothing to
    // upgrade.
    AlreadyUpToDate
}
