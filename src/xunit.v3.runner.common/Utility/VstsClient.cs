using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit.Internal;

namespace Xunit.Runner.Common;

sealed class VstsClient : IDisposable
{
	ConcurrentQueue<IDictionary<string, object?>> addQueue = new();
	ConcurrentQueue<IDictionary<string, object?>> updateQueue = new();
	readonly ManualResetEventSlim finished = new(initialState: false);
	readonly AutoResetEvent workEvent = new(initialState: false);
	volatile bool shouldExit;
	readonly IAzureDevOpsTestClient testClient;

	public VstsClient(
		IRunnerLogger logger,
		string baseUri,
		string accessToken,
		int buildId,
		string apiVersion = "3.0-preview")
	{
		Guard.ArgumentNotNull(logger);
		Guard.ArgumentNotNullOrEmpty(baseUri);
		Guard.ArgumentNotNullOrEmpty(accessToken);

		testClient = AzureDevOpsTestClientFactory.Create(logger, baseUri, accessToken, buildId, apiVersion);
		Task.Run(RunLoop);
	}

	public void Dispose()
	{
		shouldExit = true;
		workEvent.Set();
		finished.Wait();
		finished.Dispose();
		workEvent.Dispose();
		(testClient as IDisposable)?.Dispose();
	}

	async Task RunLoop()
	{
		int? runId = null;
		try
		{
			runId = await testClient.CreateTestRunAsync();
			while (!shouldExit || !addQueue.IsEmpty || !updateQueue.IsEmpty)
			{
				workEvent.WaitOne();
				var aq = Interlocked.Exchange(ref addQueue, new ConcurrentQueue<IDictionary<string, object?>>());
				var uq = Interlocked.Exchange(ref updateQueue, new ConcurrentQueue<IDictionary<string, object?>>());
				await testClient.AddOrUpdateTestResultsAsync(true, runId.Value, aq.ToArray()).ConfigureAwait(false);
				await testClient.AddOrUpdateTestResultsAsync(false, runId.Value, uq.ToArray()).ConfigureAwait(false);
			}
		}
		finally
		{
			try
			{
				if (runId.HasValue)
					await testClient.FinishTestRunAsync(runId.Value);
			}
			catch (Exception)
			{
				// Logging kann im testClient erfolgen
			}
			finished.Set();
		}
	}

	public void AddTest(IDictionary<string, object?> request, string testUniqueID)
	{
		request.Add("UNIQUEIDKEY", testUniqueID);
		addQueue.Enqueue(request);
		workEvent.Set();
	}

	public void UpdateTest(IDictionary<string, object?> request, string testUniqueID)
	{
		request.Add("UNIQUEIDKEY", testUniqueID);
		updateQueue.Enqueue(request);
		workEvent.Set();
	}
}
