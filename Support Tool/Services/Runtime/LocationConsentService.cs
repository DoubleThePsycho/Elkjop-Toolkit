using Microsoft.Win32;

namespace Support_Tool.Services;

// Windows' own per-user location-consent prompt ("Vil du la Windows og apper fa tilgang til
// posisjonen din?") is shown the first time some first-party component (Widgets weather, Maps,
// "Find My Device", etc.) requests location for a user who hasn't answered yet. Pre-seeding the
// answer to "Deny" before that first request happens is the narrowest fix available - unlike the
// machine-wide "Turn off Windows Location Provider" policy
// (HKLM\...\LocationAndSensors\DisableLocation), this only answers the question for THIS one
// account and leaves the Location feature itself, and the customer's ability to turn it back on
// via Settings > Privacy & security > Location, completely untouched.
//
// Only ever written if the value is genuinely absent - never overwrites a real choice, whether
// made by the customer, by a previous Toolkit run, or by anything else. This is what makes
// DenyIfUnset safe to call unconditionally on every first-desktop session.
//
// NOT verified yet whether pre-seeding this value actually suppresses the dialog, or whether
// Windows shows it once regardless to confirm/notify the pre-set value - and NOT verified whether
// this runs early enough in the first-desktop session to win the race against whatever first
// triggers the prompt. If real-hardware testing shows the prompt still appears, that's a known
// limitation to document, not a bug to chase with a broader fix.
internal static class LocationConsentService
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location";
    private const string ValueName = "Value";

    public static void DenyIfUnset(Logger logger)
    {
        try
        {
            using (var readKey = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                if (readKey?.GetValue(ValueName) is not null)
                {
                    // Already answered - by the customer, by us previously, or by something
                    // else. Never touch it.
                    return;
                }
            }

            using var writeKey = Registry.CurrentUser.CreateSubKey(KeyPath);
            writeKey.SetValue(ValueName, "Deny");
            logger.Info("[LocationConsent] Pre-seeded location consent to Deny (was unset).");
        }
        catch (Exception ex)
        {
            logger.Warn($"[LocationConsent] Could not pre-seed location consent: {ex.Message}");
        }
    }
}
