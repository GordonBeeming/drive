namespace Drive.EndToEnd.Tests.Harness;

/// <summary>
/// A test that states the correct behaviour for a defect in code this suite does not own. It is skipped
/// unless <c>DRIVE_E2E_KNOWN_BUGS=1</c>, so the normal run stays green while the failing assertion stays
/// written down and runnable; delete the attribute once the defect is fixed.
/// </summary>
public sealed class KnownBugFactAttribute : FactAttribute
{
    public KnownBugFactAttribute(string defect)
    {
        if (Environment.GetEnvironmentVariable("DRIVE_E2E_KNOWN_BUGS") != "1")
        {
            Skip = "KNOWN BUG (set DRIVE_E2E_KNOWN_BUGS=1 to run): " + defect;
        }
    }
}
