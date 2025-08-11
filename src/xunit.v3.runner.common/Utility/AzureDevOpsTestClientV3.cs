using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Text;
using Xunit.Internal;
using Xunit.Sdk;
using System.Collections.Concurrent;

namespace Xunit.Runner.Common;

public class AzureDevOpsTestClientV3 : IAzureDevOpsTestClient, IDisposable
{
	static readonly System.Net.Http.Headers.MediaTypeWithQualityHeaderValue JsonMediaType = new("application/json");
	static readonly HttpMethod PatchHttpMethod = new("PATCH");
	const string UNIQUEIDKEY = "UNIQUEIDKEY";

	private readonly string baseUri;
	private readonly int buildId;
	private readonly HttpClient client;
	private readonly IRunnerLogger logger;
	private readonly ConcurrentDictionary<string, int> testToTestIdMap = new();

	public AzureDevOpsTestClientV3(IRunnerLogger logger, string baseUri, string accessToken, int buildId)
	{
		this.logger = logger;
		this.baseUri = baseUri;
		this.buildId = buildId;
		client = new HttpClient();
		client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
	}

	public void Dispose()
	{
		client.Dispose();
		GC.SuppressFinalize(this);
	}

	public async Task<int> CreateTestRunAsync()
	{
		var buffer = new StringBuilder();
		using (var messageSerializer = new JsonObjectSerializer(buffer))
		{
			messageSerializer.Serialize("name", string.Format(CultureInfo.CurrentCulture, "xUnit Runner Test Run on {0:o}", DateTime.UtcNow));
			using (var buildSerializer = messageSerializer.SerializeObject("build"))
				buildSerializer.Serialize("id", buildId);
			messageSerializer.Serialize("isAutomated", true);
		}

		var bodyString = buffer.ToString();
		var url = baseUri + "?api-version=1.0";
		var responseString = default(string);

		try
		{
			var bodyBytes = Encoding.UTF8.GetBytes(bodyString);

			using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(bodyBytes) };
			request.Content.Headers.ContentType = JsonMediaType;
			request.Headers.Accept.Add(JsonMediaType);

			using var tcs = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			var response = await client.SendAsync(request, tcs.Token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				logger.LogWarning($"When sending 'POST {url}', received status code '{response.StatusCode}'; request body: {bodyString}");
			}

			responseString = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
			return !JsonDeserializer.TryDeserialize(responseString, out var root)
				? throw new InvalidOperationException("Response was not JSON")
				: root is not IReadOnlyDictionary<string, object?> rootObject
					? throw new InvalidOperationException("Response was not a JSON object")
					: !rootObject.TryGetValue("id", out var idProp) || idProp is not decimal id || id % 1 != 0
						? throw new InvalidOperationException("Response JSON did not have an integer 'id' property")
						: (int)id;
		}
		catch (Exception ex)
		{
			logger.LogError($"When sending 'POST {url}' with body '{bodyString}'\nexception was thrown: {ex.Message}\nresponse string:\n{responseString}");
			throw;
		}
	}

	public async Task FinishTestRunAsync(int testRunId)
	{
		var buffer = new StringBuilder();
		using (var messageSerializer = new JsonObjectSerializer(buffer))
		{
			messageSerializer.Serialize("completedDate", DateTimeOffset.UtcNow);
			messageSerializer.Serialize("state", "completed");
		}

		var bodyString = buffer.ToString();
		var url = string.Format(CultureInfo.InvariantCulture, "{0}/{1}?api-version=1.0", baseUri, testRunId);

		try
		{
			var bodyBytes = Encoding.UTF8.GetBytes(bodyString);

			using var request = new HttpRequestMessage(PatchHttpMethod, url) { Content = new ByteArrayContent(bodyBytes) };
			request.Content.Headers.ContentType = JsonMediaType;
			request.Headers.Accept.Add(JsonMediaType);

			using var tcs = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			var response = await client.SendAsync(request, tcs.Token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				logger.LogWarning($"When sending 'PATCH {url}', received status code '{response.StatusCode}'; request body: {bodyString}");
			}
		}
		catch (Exception ex)
		{
			logger.LogError($"When sending 'PATCH {url}' with body '{bodyString}', exception was thrown: {ex.Message}");
			throw;
		}
	}

	public async Task AddOrUpdateTestResultsAsync(bool isAdd, int runId, ICollection<IDictionary<string, object?>> body)
	{
		if (body.Count == 0)
			return;

		List<string>? added = null;
		if (isAdd)
		{
			added = new List<string>(body.Count);
			foreach (var item in body)
			{
				var test = (string?)item[UNIQUEIDKEY];
				Guard.NotNull("Pulled null test unique ID from work queue", test);
				item.Remove(UNIQUEIDKEY);
				added.Add(test);
			}
		}
		else
		{
			foreach (var item in body)
			{
				var test = (string?)item[UNIQUEIDKEY];
				Guard.NotNull("Pulled null test unique ID from work queue", test);
				item.Remove(UNIQUEIDKEY);
				var testId = testToTestIdMap[test];
				item.Add("id", testId);
			}
		}

		var method = isAdd ? HttpMethod.Post : PatchHttpMethod;
		var bodyString = ToJson(body);
		var url = string.Format(CultureInfo.InvariantCulture, "{0}/{1}/results?api-version=3.0-preview", baseUri, runId);

		try
		{
			var bodyBytes = Encoding.UTF8.GetBytes(bodyString);

			using var request = new HttpRequestMessage(method, url) { Content = new ByteArrayContent(bodyBytes) };
			request.Content.Headers.ContentType = JsonMediaType;
			request.Headers.Accept.Add(JsonMediaType);

			using var tcs = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			var response = await client.SendAsync(request, tcs.Token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				logger.LogWarning($"When sending '{method} {url}', received status code '{response.StatusCode}'; request body:\n{bodyString}");
			}

			if (isAdd)
			{
				var respString = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
				if (!JsonDeserializer.TryDeserialize(respString, out var root))
					throw new InvalidOperationException("Response was not JSON");
				if (root is not IReadOnlyDictionary<string, object?> rootObject)
					throw new InvalidOperationException($"JSON response was not in the proper format (expected Object, got {root?.GetType().Name ?? "null"})");
				if (!rootObject.TryGetValue("value", out var testCasesValue) || testCasesValue is not object?[] testCases)
					throw new InvalidOperationException("JSON response was missing top-level 'value' array");
				for (var i = 0; i < testCases.Length; ++i)
				{
					var testCase = testCases[i];
					if (testCase is not IReadOnlyDictionary<string, object?> testCaseObject)
						throw new InvalidOperationException($"JSON response value element {i} was not in the proper format (expected Object, got {testCase?.GetType().Name ?? "null"})");
					if (!testCaseObject.TryGetValue("id", out var idProp) || idProp is not decimal id || id % 1 != 0)
						throw new InvalidOperationException($"JSON response value element {i} is missing an 'id' property or it wasn't an integer");
					var test = added![i];
					testToTestIdMap[test] = (int)id;
				}
			}
		}
		catch (Exception ex)
		{
			logger.LogError($"When sending '{method} {url}' with body '{bodyString}', exception was thrown: {ex.Message}");
			throw;
		}
	}

	static string ToJson(IEnumerable<IDictionary<string, object?>> data)
	{
		var buffer = new StringBuilder();
		using (var rootSerializer = new JsonArraySerializer(buffer))
			foreach (var dataRow in data)
				using (var objectSerializer = rootSerializer.SerializeObject())
					foreach (var kvp in dataRow)
						if (kvp.Value is long longValue)
							objectSerializer.Serialize(kvp.Key, longValue);
						else if (kvp.Value is DateTimeOffset dtoValue)
							objectSerializer.Serialize(kvp.Key, dtoValue);
						else
							objectSerializer.Serialize(kvp.Key, kvp.Value as string, includeNullValues: true);
		return buffer.ToString();
	}
}
