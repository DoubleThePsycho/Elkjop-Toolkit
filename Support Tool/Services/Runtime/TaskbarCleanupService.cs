using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Support_Tool.Services;

// Shop-policy taskbar defaults for a newly-configured customer account (TODO.md) - three
// one-time PER-USER preferences, applied exactly once via the same first-desktop hook
// LocationConsentService uses. Deliberately only ever writes the per-user HKCU preference value
// Settings itself would write (e.g. SearchboxTaskbarMode/ShowTaskViewButton), never the
// machine-wide ADMX policy equivalents (e.g. ConfigureSearchOnTaskbarMode under
// HKLM\SOFTWARE\Policies\...) - the goal is a one-time default the customer owns afterward and
// can freely change again in Settings, never a standing restriction.
//
// Each setting is its own try/catch, logged on failure, never blocking the others - and nothing
// here ever restarts explorer.exe; only a WM_SETTINGCHANGE broadcast is attempted to refresh the
// taskbar without a full shell restart during the fragile first-desktop window
// StartMenuDismisser is actively working in.
internal static class TaskbarCleanupService
{
    public static void Apply(Logger logger)
    {
        TrySetTaskViewButton(logger);
        TrySetSearchboxMode(logger);
        // "Resume" badge (Settings > Personalization > Taskbar > Taskbar items) is explicitly
        // NOT implemented here - its underlying registry mechanism (likely the Windows 11
        // cross-device Resume feature, HKCU\...\CrossDeviceResume\Configuration\IsResumeAllowed)
        // is unconfirmed and the feature itself may not even exist on the shop's deployed
        // Windows 11 build yet (it only began rolling out in very recent Insider/Beta builds).
        // Do not guess a key here - confirm on the real target build first.

        TryBroadcastSettingChange(logger);
    }

    // HKCU\...\Explorer\Advanced, ShowTaskViewButton = 0. Well-established across sources - the
    // one setting in this service confident enough to ship without further on-build
    // verification.
    private static void TrySetTaskViewButton(Logger logger)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            key.SetValue("ShowTaskViewButton", 0, RegistryValueKind.DWord);
            logger.Info("[TaskbarCleanup] Disabled the Task View taskbar button.");
        }
        catch (Exception ex)
        {
            logger.Warn($"[TaskbarCleanup] Could not set ShowTaskViewButton: {ex.Message}");
        }
    }

    // HKCU\...\Search, SearchboxTaskbarMode - intentionally NOT implemented. Sources disagree on
    // which DWORD value actually means "Search icon and label" (2 vs. 3 depending on the source),
    // and this toolkit's own house rule is to never hardcode a contested value - confirm on the
    // real target build by selecting "Search icon and label" in Settings and reading back the
    // live registry value, then fill this in. Left as a deliberate no-op rather than a guess.
    private static void TrySetSearchboxMode(Logger logger)
    {
        logger.Info("[TaskbarCleanup] Search box mode not set - the correct SearchboxTaskbarMode DWORD is unconfirmed; see TaskbarCleanupService's own remarks.");
    }

    // Settings' own UI doesn't visibly restart explorer.exe for these toggles, which suggests a
    // WM_SETTINGCHANGE broadcast is what the taskbar listens for - attempted here, with no
    // Explorer-restart fallback if it turns out insufficient (that's left for Explorer's next
    // natural start, not forced during first-desktop setup).
    private static void TryBroadcastSettingChange(Logger logger)
    {
        try
        {
            NativeMethods.SendMessageTimeout(
                NativeMethods.HWND_BROADCAST,
                NativeMethods.WM_SETTINGCHANGE,
                IntPtr.Zero,
                "TraySettings",
                NativeMethods.SMTO_ABORTIFHUNG,
                5000,
                out _);
        }
        catch (Exception ex)
        {
            logger.Warn($"[TaskbarCleanup] WM_SETTINGCHANGE broadcast failed: {ex.Message}");
        }
    }

    private static class NativeMethods
    {
        public static readonly IntPtr HWND_BROADCAST = new(0xffff);
        public const uint WM_SETTINGCHANGE = 0x001A;
        public const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    }
}
