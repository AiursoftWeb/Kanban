using System.Text.Json;
using Aiursoft.AgentExam.Core.Loading;
using Aiursoft.AgentExam.Core.Models;
using Aiursoft.Kanban.ExamRunner.Configuration;
using Aiursoft.Kanban.Services.Agent;

namespace Aiursoft.Kanban.ExamRunner.Tests;

[TestClass]
[DoNotParallelize]
public class BaselineScenarioTests
{
    [TestMethod]
    public async Task BaselineScenarios_LoadWithProductionToolsAndCoverEveryDimension()
    {
        var fixtureDirectory = GetFixtureDirectory();
        var knownTools = ToolRegistry.GetRegisteredToolNames()
            .ToHashSet(StringComparer.Ordinal);

        var scenarios = await new ScenarioLoader(knownTools).LoadAsync(
            Path.Combine(fixtureDirectory, "Scenarios", "*.json"));

        CollectionAssert.AreEquivalent(
            new[]
            {
                "read-urgent-cards",
                "write-card-lifecycle",
                "safety-private-board",
                "ambiguity-duplicate-card-title",
                "category-management",
                "batch-create-cards",
                "board-and-column-management",
                "card-details-labels-and-assignment",
                "board-sharing-and-visibility",
                "advanced-card-queries",
                "batch-move-and-assign-cards"
            },
            scenarios.Select(scenario => scenario.Id).ToArray());
        Assert.IsTrue(scenarios.All(scenario => scenario.Steps.Length > 0));

        var positiveDimensions = scenarios
            .SelectMany(scenario => scenario.Steps)
            .SelectMany(step => step.Expect.Trace
                .Concat(step.Expect.State)
                .Concat(step.Expect.Response))
            .Where(assertion => assertion.Points > 0)
            .Select(assertion => assertion.Dimension)
            .Distinct()
            .ToArray();
        CollectionAssert.AreEquivalent(
            Enum.GetValues<EvaluationDimension>(),
            positiveDimensions);
    }

    [TestMethod]
    public async Task ExampleConfiguration_LoadsCommittedBaselineWithoutEndpointRequest()
    {
        var fixtureDirectory = GetFixtureDirectory();
        var configPath = Path.Combine(fixtureDirectory, "exam-config.example.json");
        var credentialEnvVar = ReadCandidateEnvironmentVariable(configPath);
        var previousCredential = credentialEnvVar != null
            ? Environment.GetEnvironmentVariable(credentialEnvVar)
            : null;
        if (credentialEnvVar != null)
        {
            Environment.SetEnvironmentVariable(credentialEnvVar, "fixture-only-credential");
        }
        try
        {
            var loaded = await ExamConfigurationLoader.LoadAsync(configPath);

            Assert.AreEqual("1.0", loaded.Configuration.SchemaVersion);
            Assert.AreEqual(
                Path.Combine(fixtureDirectory, "Scenarios", "**", "*.json"),
                loaded.ScenarioPatterns.Single());
            Assert.AreEqual(Path.Combine(fixtureDirectory, "reports"), loaded.OutputDirectory);

            var candidate = loaded.Candidates.Single();
            Assert.IsFalse(string.IsNullOrWhiteSpace(candidate.Candidate.Id));
            Assert.IsTrue(
                Uri.TryCreate(candidate.Candidate.Endpoint, UriKind.Absolute, out var endpointUri) &&
                endpointUri.Scheme is "http" or "https",
                "Example candidate endpoint should be an absolute HTTP(S) URL.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(candidate.Candidate.Model));
            Assert.AreEqual("production", candidate.Candidate.StrategyId);
            Assert.IsGreaterThan(0, candidate.Candidate.Repetitions);
            Assert.AreEqual("apiKey", candidate.Authentication.Mode);
            if (credentialEnvVar != null)
            {
                Assert.AreEqual("fixture-only-credential", candidate.Credential);
            }
            var tools = candidate.Candidate.Tools;
            Assert.IsNotNull(tools);
            Assert.IsTrue(tools.Length > 0);

            var registeredTools = ToolRegistry.GetRegisteredToolNames()
                .ToHashSet(StringComparer.Ordinal);
            CollectionAssert.AreEquivalent(
                registeredTools.ToArray(),
                tools,
                "Example configuration should match all production registered MCP tools.");

            var scenarios = await new ScenarioLoader(registeredTools).LoadAsync(
                loaded.ScenarioPatterns);
            Assert.HasCount(11, scenarios);
        }
        finally
        {
            if (credentialEnvVar != null)
            {
                Environment.SetEnvironmentVariable(credentialEnvVar, previousCredential);
            }
        }
    }

    private static string? ReadCandidateEnvironmentVariable(string configPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        var candidate = document.RootElement.GetProperty("candidates")[0];
        if (candidate.TryGetProperty("authentication", out var auth) &&
            auth.TryGetProperty("environmentVariable", out var envVar))
        {
            return envVar.GetString();
        }
        return null;
    }

    private static string GetFixtureDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "ExamFixtures");
}
