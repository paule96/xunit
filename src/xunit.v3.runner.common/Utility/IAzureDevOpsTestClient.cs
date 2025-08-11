using System.Collections.Generic;
using System.Threading.Tasks;

namespace Xunit.Runner.Common;

public interface IAzureDevOpsTestClient
{
	Task<int> CreateTestRunAsync();
	Task FinishTestRunAsync(int testRunId);
	Task AddOrUpdateTestResultsAsync(bool isAdd, int runId, ICollection<IDictionary<string, object?>> body);
}
