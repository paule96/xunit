using Xunit.Runner.Common;

public static class AzureDevOpsTestClientFactory
{
	public static IAzureDevOpsTestClient Create(
		IRunnerLogger logger,
		string baseUri,
		string accessToken,
		int buildId,
		string apiVersion = "3.0-preview")
	{
		// Später kann hier anhand apiVersion die passende Implementierung gewählt werden
		// Aktuell nur v3
		return new AzureDevOpsTestClientV3(logger, baseUri, accessToken, buildId);
	}
}
