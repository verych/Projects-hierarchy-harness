namespace Harness.IntegrationTests;

/// <summary>Missing external access is reported as skipped, never as a successful real-provider check.</summary>
public sealed class RealProviderFactAttribute : FactAttribute
{
    public RealProviderFactAttribute(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) != "1")
            Skip = $"Real provider smoke requires {variable}=1 and an authenticated CLI.";
    }
}
