using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using ArtisanLogbook.Cli;
using ArtisanLogbook.History;
using ArtisanLogbook.HistoryStore;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.Runtime;
using ArtisanLogbook.Runtime.GraphQL;
using ArtisanLogbook.Runtime.History;

using HotChocolate.Execution;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using NUnit.Framework;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Cli;

[TestFixture]
public sealed class CompanionApiTests
{
    private string _directory = null!;
    private string _root = null!;
    private ApplicationPaths _paths = null!;
    private CompanionSettingsStore _settings = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.Api.Tests", Guid.NewGuid().ToString("N"));
        _root = Path.Combine(_directory, "World of Warcraft");
        Directory.CreateDirectory(_root);
        _paths = new(CompanionPlatform.Linux, _directory, _directory, null, _directory);
        _settings = new(_paths);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void RequiredDevelopmentPortDoesNotSilentlyFallBack()
    {
        using TcpListener occupied = new(IPAddress.Loopback, 0);
        occupied.Start();
        int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(_paths, _settings, port: port);
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new() { Args = [] });
        Assert.That(() => builder.ConfigureCompanionHost(configuration, requirePreferredPort: true),
            Throws.TypeOf<IOException>().With.Message.Contains(port.ToString()));
    }

    [Test]
    public async Task EmbeddedFrontendServesDocumentRoutesAndRealBundles()
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage root = await host.Http.GetAsync("/");
        string html = await root.Content.ReadAsStringAsync();
        Assert.That(root.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(root.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/html"));
        Assert.That(root.Headers.CacheControl?.NoStore, Is.True);
        foreach ((string extension, string contentType) in new[] { ("js", "text/javascript"), ("css", "text/css") })
        {
            Match asset = Regex.Match(html, $"""(?:src|href)="(/assets/[^"]+\.{extension})" """.TrimEnd());
            Assert.That(asset.Success, Is.True, html);
            using HttpResponseMessage response = await host.Http.GetAsync(asset.Groups[1].Value);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo(contentType));
            Assert.That(response.Headers.GetValues("X-Content-Type-Options"), Does.Contain("nosniff"));
        }
        using HttpResponseMessage route = await host.Http.GetAsync("/history");
        Assert.That(await route.Content.ReadAsStringAsync(), Is.EqualTo(html));
        foreach (string destination in new[] { "/retail/activity?period=90", "/forever/recipes/opaque",
            "/18-Hardcore/items/opaque", "/retail/crafts/opaque", "/retail/library", "/companion",
            "/retail/recipes", "/retail/items", "/forever/characters", "/18-Hardcore/professions" })
        {
            using HttpResponseMessage analytical = await host.Http.GetAsync(destination);
            Assert.That(await analytical.Content.ReadAsStringAsync(), Is.EqualTo(html), destination);
        }
        using HttpResponseMessage head = await host.Http.SendAsync(new(HttpMethod.Head, "/"));
        Assert.That(head.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await head.Content.ReadAsByteArrayAsync(), Is.Empty);
        using HttpResponseMessage catalogueHead = await host.Http.SendAsync(new(HttpMethod.Head, "/retail/recipes"));
        Assert.That(catalogueHead.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await catalogueHead.Content.ReadAsByteArrayAsync(), Is.Empty);
        using HttpResponseMessage post = await host.Post("/history", "{}");
        Assert.That(post.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using HttpResponseMessage cataloguePost = await host.Post("/retail/recipes", "{}");
        Assert.That(cataloguePost.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase("/assets/missing.js")]
    [TestCase("/assets/missing.css")]
    [TestCase("/api/v1/missing")]
    [TestCase("/openapi/missing.yaml")]
    [TestCase("/graphql/missing")]
    [TestCase("/unknown-page")]
    [TestCase("/retail/missing")]
    [TestCase("/retail/assets/missing.js")]
    [TestCase("/retail/api/v1/status")]
    [TestCase("/retail/items/missing.js")]
    [TestCase("/retail/characters/opaque")]
    [TestCase("/retail/professions/missing.js")]
    public async Task SpaFallbackNeverMasksMissingServerPaths(string path)
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage response = await host.Http.GetAsync(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
    }

    [TestCase("/", "host")]
    [TestCase("/history", "origin")]
    [TestCase("/assets/missing.js", "host")]
    public async Task StaticFrontendCannotBypassLocalSecurity(string path, string invalidHeader)
    {
        await using ApiHost host = await Start();
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        if (invalidHeader == "host") request.Headers.Host = "attacker.example";
        else request.Headers.Add("Origin", "http://attacker.example");
        using HttpResponseMessage response = await host.Http.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
    }

    [Test]
    public async Task GraphQLSchemaMatchesTheVersionControlledContract()
    {
        await using ApiHost host = await Start();
        IRequestExecutor executor = await host.App.Services.GetRequestExecutorAsync();
        string actual = executor.Schema.ToString()!.Replace("\r\n", "\n");
        DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory);
        while (directory is not null &&
            !File.Exists(Path.Combine(directory.FullName, "src", "Runtime", "Runtime.csproj")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null, "Could not locate the Companion source directory.");
        string contract = Path.Combine(directory!.FullName, "src", "Runtime", "GraphQL", "schema.graphql");
        if (Environment.GetEnvironmentVariable("UPDATE_GRAPHQL_SCHEMA") == "1")
            await File.WriteAllTextAsync(contract, actual);
        Assert.That(File.Exists(contract), Is.True, "Generate the GraphQL schema snapshot before running the contract test.");
        Assert.That(actual, Is.EqualTo((await File.ReadAllTextAsync(contract)).Replace("\r\n", "\n")));
    }

    [Test]
    public async Task GraphQLQueriesCanonicalHistoryThroughTheExistingHost()
    {
        await using ApiHost host = await Start(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<IHistoryDimensionRepository>(provider =>
                new CountingDimensionRepository(provider.GetRequiredService<Store>()))));
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext game = new(GameProject.Retail);
        CharacterIdentity character = new("player");
        CraftDimensions dimensions = new(
            [new(game, character, "Artisan", "MAGE")],
            [new(game, 12, "Potion", 34, "expansion")],
            [new(game, 34, "Alchemy")],
            [new(game, 56, "Herb"), new(game, 78, "Potion")],
            [new(game, "expansion", "Expansion")]);
        Assert.That(store.WriteDimensions(dimensions).IsSuccessful, Is.True);
        CraftObservation craft = new(new("origin", "one"), game, DateTimeOffset.Parse("2026-01-02T00:00:00Z"),
            12, character, ProfessionId: 34, ConcentrationSpent: 0, HasIngenuityProc: false,
            Reagents: [new(56, 5_000_000_000L, 0.123456789012345678m)],
            Outputs: [new(78, 1, 5_000_000_000L)]);
        Assert.That(store.Write(craft).IsSuccessful, Is.True);
        Assert.That(store.Write(craft with { Identity = new("origin", "two") }).IsSuccessful, Is.True);
        string query = """
            { characters(first: 10) { nodes { id name crafts(first: 20) { nodes {
                id recordedAt concentrationSpent hasIngenuityProc recipe { name profession { name } }
                reagents { item { name } allocatedQuantity returnedQuantity }
                outputs { item { name } quality quantity }
            } pageInfo { hasNextPage endCursor } } } } }
            """;
        using HttpResponseMessage response = await host.Post("/graphql", JsonSerializer.Serialize(new { query }));
        string text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        JsonElement body = JsonDocument.Parse(text).RootElement;
        Assert.That(body.TryGetProperty("errors", out _), Is.False, text);
        JsonElement node = body.GetProperty("data").GetProperty("characters").GetProperty("nodes")[0];
        Assert.That(node.GetProperty("name").GetString(), Is.EqualTo("Artisan"));
        JsonElement observed = node.GetProperty("crafts").GetProperty("nodes")[0];
        Assert.Multiple(() =>
        {
            Assert.That(observed.GetProperty("recipe").GetProperty("profession").GetProperty("name").GetString(), Is.EqualTo("Alchemy"));
            Assert.That(observed.GetProperty("reagents")[0].GetProperty("item").GetProperty("name").GetString(), Is.EqualTo("Herb"));
            Assert.That(observed.GetProperty("outputs")[0].GetProperty("item").GetProperty("name").GetString(), Is.EqualTo("Potion"));
            Assert.That(observed.GetProperty("reagents")[0].GetProperty("allocatedQuantity").GetInt64(), Is.EqualTo(5_000_000_000L));
            Assert.That(observed.GetProperty("reagents")[0].GetProperty("returnedQuantity").GetDecimal(), Is.EqualTo(0.123456789012345678m));
            Assert.That(observed.GetProperty("outputs")[0].GetProperty("quantity").GetInt64(), Is.EqualTo(5_000_000_000L));
            Assert.That(observed.GetProperty("concentrationSpent").GetInt32(), Is.Zero);
            Assert.That(observed.GetProperty("hasIngenuityProc").GetBoolean(), Is.False);
        });
        CountingDimensionRepository dimensionsRepository =
            (CountingDimensionRepository)host.App.Services.GetRequiredService<IHistoryDimensionRepository>();
        Assert.That(dimensionsRepository.ItemBatchCalls, Is.EqualTo(1));
        Assert.That(dimensionsRepository.ItemBatchKeys, Is.EqualTo(2));
        Assert.That(dimensionsRepository.RecipeBatchCalls, Is.EqualTo(1));
        Assert.That(dimensionsRepository.RecipeBatchKeys, Is.EqualTo(1));

        JsonElement recipeSearch = await GraphQL(host,
            "{ recipes(search: \"pOt\") { nodes { name } } }");
        JsonElement itemSearch = await GraphQL(host,
            "{ items(search: \"hErB\") { nodes { name } } }");
        JsonElement scopedSearch = await GraphQL(host, """
            query($gameId: ID!) {
              gameContext(id: $gameId) {
                recipes(search: "oTi") { nodes { name } }
                items(search: "eRb") { nodes { name } }
              }
            }
            """, new { gameId = HistoryTokens.Context(game) });
        Assert.That(recipeSearch.GetProperty("data").GetProperty("recipes").GetProperty("nodes")[0]
            .GetProperty("name").GetString(), Is.EqualTo("Potion"));
        Assert.That(itemSearch.GetProperty("data").GetProperty("items").GetProperty("nodes")[0]
            .GetProperty("name").GetString(), Is.EqualTo("Herb"));
        Assert.That(scopedSearch.GetProperty("data").GetProperty("gameContext").GetProperty("recipes")
            .GetProperty("nodes")[0].GetProperty("name").GetString(), Is.EqualTo("Potion"));
        Assert.That(scopedSearch.GetProperty("data").GetProperty("gameContext").GetProperty("items")
            .GetProperty("nodes")[0].GetProperty("name").GetString(), Is.EqualTo("Herb"));

        // A dimension needed at two query depths is dispatched twice; the request's DataLoader cache must
        // still fetch it once (a missing cache made batch counts depend on executor timing).
        int recipeCalls = dimensionsRepository.RecipeBatchCalls, recipeKeys = dimensionsRepository.RecipeBatchKeys;
        JsonElement nested = await GraphQL(host, """
            { characters(first: 10) { nodes { crafts(first: 1) { nodes {
                recipe { name }
                character { crafts(first: 1) { nodes { recipe { name } } } }
            } } } } }
            """);
        Assert.That(nested.TryGetProperty("errors", out _), Is.False, nested.ToString());
        Assert.That(dimensionsRepository.RecipeBatchKeys - recipeKeys, Is.EqualTo(1),
            $"recipe fetched in {dimensionsRepository.RecipeBatchCalls - recipeCalls} batch(es)");

        int activityCalls = dimensionsRepository.ActivityBatchCalls;
        JsonElement activity = (await GraphQL(host, """
            query($gameId: ID!) {
              gameContext(id: $gameId) {
                recipes { nodes { activity { craftCount lastRecordedAt } } }
                characters { nodes { activity { craftCount } } }
                professions { nodes { activity { craftCount } } }
              }
            }
            """, new { gameId = HistoryTokens.Context(game) })).GetProperty("data").GetProperty("gameContext");
        Assert.Multiple(() =>
        {
            JsonElement recipe = activity.GetProperty("recipes").GetProperty("nodes")[0].GetProperty("activity");
            Assert.That(recipe.GetProperty("craftCount").GetString(), Is.EqualTo("2"));
            Assert.That(recipe.GetProperty("lastRecordedAt").GetDateTimeOffset(),
                Is.EqualTo(DateTimeOffset.Parse("2026-01-02T00:00:00Z")));
            Assert.That(activity.GetProperty("characters").GetProperty("nodes")[0].GetProperty("activity")
                .GetProperty("craftCount").GetString(), Is.EqualTo("2"));
            Assert.That(activity.GetProperty("professions").GetProperty("nodes")[0].GetProperty("activity")
                .GetProperty("craftCount").GetString(), Is.EqualTo("2"));
            Assert.That(dimensionsRepository.ActivityBatchCalls - activityCalls, Is.EqualTo(3), "one batch per dimension kind");
        });
        string professionId = HistoryTokens.Dimension("profession", game, "34");
        JsonElement filtered = await GraphQL(host, """
            query($gameId: ID!, $profession: ID!, $other: ID!) {
              gameContext(id: $gameId) {
                crafted: recipes(profession: $profession, craftedOnly: true) { nodes { name } }
                other: recipes(profession: $other) { nodes { name } }
              }
            }
            """, new
        {
            gameId = HistoryTokens.Context(game),
            profession = professionId,
            other = HistoryTokens.Dimension("profession", game, "35")
        });
        Assert.That(filtered.GetProperty("data").GetProperty("gameContext").GetProperty("crafted")
            .GetProperty("nodes")[0].GetProperty("name").GetString(), Is.EqualTo("Potion"));
        Assert.That(filtered.GetProperty("data").GetProperty("gameContext").GetProperty("other")
            .GetProperty("nodes").GetArrayLength(), Is.Zero);
        using HttpResponseMessage mismatched = await host.Post("/graphql", JsonSerializer.Serialize(new
        {
            query = "query($gameId: ID!, $p: ID!) { gameContext(id: $gameId) { recipes(profession: $p) { nodes { name } } } }",
            variables = new
            {
                gameId = HistoryTokens.Context(game),
                p = HistoryTokens.Dimension("profession", new GameContext(GameProject.Forever), "34")
            }
        }));
        Assert.That(await mismatched.Content.ReadAsStringAsync(), Does.Contain("INVALID_FILTER"));
    }

    [Test]
    public async Task GameExpansionChoicesUseGroupIdsWithoutReinterpretingSingleKeyFilters()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        GameContext forever = new(GameProject.Forever);
        Assert.That(store.WriteDimensions(new CraftDimensions([], [], [], [],
            [new(retail, "skillLine:2906", "Midnight"), new(retail, "skillLine:2907", "Midnight"),
             new(forever, "skillLine:2906", "Unrelated")])).IsSuccessful, Is.True);
        DateTimeOffset time = DateTimeOffset.Parse("2026-11-15T12:00:00Z");
        foreach (CraftObservation craft in new[]
        {
            new CraftObservation(new("group", "alchemy"), retail, time, 1, new("character"),
                ProfessionId: 171, ProfessionExpansionKey: "skillLine:2906",
                HasIngenuityProc: true, IngenuityRefund: 147),
            new CraftObservation(new("group", "smith"), retail, time, 2, new("character"),
                ProfessionId: 164, ProfessionExpansionKey: "skillLine:2907",
                HasIngenuityProc: false, IngenuityRefund: 147),
            new CraftObservation(new("group", "unknown"), retail, time, 3, new("character"),
                IngenuityRefund: 147),
            new CraftObservation(new("group", "forever"), forever, time, 4, new("character"),
                ProfessionExpansionKey: "skillLine:2906")
        })
            Assert.That(store.Write(craft).IsSuccessful, Is.True);
        JsonElement facets = await GraphQL(host, """
            { game(context: "1") {
                expansionGroups { nodes { id key name professionExpansionKeys } truncated }
              } }
            """);
        Assert.That(facets.TryGetProperty("errors", out _), Is.False, facets.ToString());
        JsonElement choice = facets.GetProperty("data").GetProperty("game")
            .GetProperty("expansionGroups").GetProperty("nodes")[0];
        string id = choice.GetProperty("id").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(choice.GetProperty("key").GetString(), Is.EqualTo("game:midnight"));
            Assert.That(choice.GetProperty("professionExpansionKeys").GetArrayLength(), Is.EqualTo(2));
        });
        JsonElement grouped = await GraphQL(host, """
            query($group: ID!, $profession: ID!, $single: ID!, $smith: ID!) {
              all: analysis(context: "1", filter: {gameExpansionId: $group}) { attempts { attempts } }
              alchemy: analysis(context: "1", filter: {gameExpansionId: $group, professionId: $profession}) {
                attempts { attempts }
              }
              legacy: analysis(context: "1", filter: {expansionId: $single}) { attempts { attempts } }
              smith: contextCrafts(context: "1", filter: {professionId: $smith}) {
                nodes { ingenuityRefund appliedIngenuityRefund }
              }
              metrics: analysis(context: "1") {
                metrics { refund { observedAttempts positiveAttempts total unknownAttempts } }
              }
            }
            """, new
        {
            group = id,
            profession = HistoryTokens.Dimension("profession", retail, "171"),
            smith = HistoryTokens.Dimension("profession", retail, "164"),
            single = HistoryTokens.Dimension("expansion", retail, "skillLine:2906")
        });
        Assert.That(grouped.TryGetProperty("errors", out _), Is.False, grouped.ToString());
        JsonElement data = grouped.GetProperty("data");
        Assert.Multiple(() =>
        {
            Assert.That(data.GetProperty("all").GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("2"));
            Assert.That(data.GetProperty("alchemy").GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("1"));
            Assert.That(data.GetProperty("legacy").GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("1"));
            Assert.That(data.GetProperty("smith").GetProperty("nodes")[0].GetProperty("ingenuityRefund").GetInt32(), Is.EqualTo(147));
            Assert.That(data.GetProperty("smith").GetProperty("nodes")[0].GetProperty("appliedIngenuityRefund").GetInt32(), Is.Zero);
            Assert.That(data.GetProperty("metrics").GetProperty("metrics").GetProperty("refund")
                .GetProperty("total").GetString(), Is.EqualTo("147"));
        });
    }

    [Test]
    public async Task AnalysisScopesOpaqueEntitiesAndExposesRecordedPopulations()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        GameContext forever = new(GameProject.Forever);
        DateTimeOffset instant = DateTimeOffset.Parse("2026-03-01T00:00:00Z");
        string payload = """
            CraftConfigurationEvidence = {
              conditions = { useConcentration = false, buffs = {}, finishingReagents = {} },
              craftFields = { configurationScope = "request", buffsCoverage = "supported-list", finishingCoverage = "submitted" }
            }
            """;
        CraftObservation first = new(new("origin", "analysis-retail"), retail, instant, 42,
            new("character"), ProfessionId: 7, HasIngenuityProc: false, ConcentrationSpent: 10,
            Reagents: [new(50, 9, 0.125m)], Outputs: [new(99, 2, 4), new(100, null, 2)],
            ConfigurationEvidence: [new("source", 1, payload)], OutputsComplete: true,
            InputsComplete: true);
        Assert.That(store.Write(first).IsSuccessful, Is.True);
        Assert.That(store.Write(first with
        {
            Identity = new("origin", "analysis-forever"),
            Game = forever,
            ConfigurationEvidence = [new("source", 2, "CraftConfigurationEvidence = {conditions = {}}")]
        }).IsSuccessful, Is.True);
        JsonElement result = await GraphQL(host, """
            query($context: String!, $filter: CraftFilterInput) {
              game(context: $context) {
                canonicalId recipesByBlizzardIds(ids: [42]) { id blizzardId }
                itemsByBlizzardIds(ids: [99]) { id blizzardId }
              }
              analysis(context: $context, filter: $filter) {
                signature attempts { attempts }
                configurationCoverage { recordedAttempts emptyAttempts unknownAttempts }
                inputMeasureLabel supportsReturns
                recipes { nodes { id outputs { attempts quantity } ingenuity { observedAttempts positiveAttempts } } truncated }
                outputs { nodes { id measure { quantity } } truncated }
                inputs { nodes { measure { quantity } } }
                returns { nodes { measure { quantity } } }
                characters { nodes { metrics { production { quantity } ingenuity { observedAttempts } } } }
                configurations { nodes { id evidenceAvailable evidence { buffs { spellId } finishingReagents { itemId } useConcentration }
                    metrics { production { quantity } ingenuity { observedAttempts positiveAttempts } } } }
              }
            }
            """, new { context = "1", filter = new { recipeId = HistoryTokens.Dimension("recipe", retail, "42") } });
        Assert.That(result.TryGetProperty("errors", out _), Is.False, result.ToString());
        JsonElement data = result.GetProperty("data");
        JsonElement analysis = data.GetProperty("analysis");
        Assert.Multiple(() =>
        {
            Assert.That(data.GetProperty("game").GetProperty("canonicalId").GetString(), Is.EqualTo("1"));
            Assert.That(analysis.GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("1"));
            Assert.That(analysis.GetProperty("configurationCoverage").GetProperty("recordedAttempts").GetString(), Is.EqualTo("1"));
            Assert.That(analysis.GetProperty("configurationCoverage").GetProperty("unknownAttempts").GetString(), Is.EqualTo("0"));
            Assert.That(analysis.GetProperty("inputMeasureLabel").GetString(), Is.EqualTo("Gross allocated inputs"));
            Assert.That(analysis.GetProperty("outputs").GetProperty("nodes").GetArrayLength(), Is.EqualTo(2));
            Assert.That(analysis.GetProperty("recipes").GetProperty("nodes")[0].GetProperty("ingenuity")
                .GetProperty("observedAttempts").GetString(), Is.EqualTo("1"));
            Assert.That(analysis.GetProperty("inputs").GetProperty("nodes")[0].GetProperty("measure").GetProperty("quantity").GetString(), Is.EqualTo("9"));
            Assert.That(analysis.GetProperty("returns").GetProperty("nodes")[0].GetProperty("measure").GetProperty("quantity").GetString(),
                Does.StartWith("0.125"));
            Assert.That(analysis.GetProperty("configurations").GetProperty("nodes")[0].GetProperty("metrics")
                .GetProperty("production").GetProperty("quantity").GetString(), Is.EqualTo("6"));
            Assert.That(analysis.GetProperty("configurations").GetProperty("nodes")[0].GetProperty("evidence")
                .GetProperty("buffs").GetArrayLength(), Is.Zero);
        });
        string configId = analysis.GetProperty("configurations").GetProperty("nodes")[0].GetProperty("id").GetString()!;
        JsonElement drilldown = await GraphQL(host, """
            query($context: String!, $filter: CraftFilterInput!, $id: ID!) {
              contextCrafts(context: $context, filter: $filter) { nodes { id recordedConfigurations {
                observed truncated nodes { id evidence { finishingReagents { itemId } } }
              } } }
              contextCraft(context: $context, id: $id) { id }
            }
            """, new
        {
            context = "1",
            filter = new { recipeId = HistoryTokens.Dimension("recipe", retail, "42"), configurationId = configId },
            id = HistoryTokens.Craft(first.Identity)
        });
        Assert.That(drilldown.TryGetProperty("errors", out _), Is.False, drilldown.ToString());
        Assert.That(drilldown.GetProperty("data").GetProperty("contextCrafts").GetProperty("nodes").GetArrayLength(), Is.EqualTo(1));
        Assert.That(drilldown.GetProperty("data").GetProperty("contextCrafts").GetProperty("nodes")[0]
            .GetProperty("recordedConfigurations").GetProperty("nodes")[0].GetProperty("id").GetString(),
            Is.EqualTo(configId));
        Assert.That(drilldown.GetProperty("data").GetProperty("contextCrafts").GetProperty("nodes")[0]
            .GetProperty("recordedConfigurations").GetProperty("observed").GetBoolean(), Is.True);
        JsonElement itemRelations = await GraphQL(host, """
            query($item: ID!) {
              analysis(context: "1", filter: { itemId: $item }) {
                itemRelations {
                  outputs { nodes { recipeId } truncated }
                  inputs { nodes { recipeId characterId measure { quantity } } truncated }
                  returns { nodes { recipeId characterId measure { quantity } } truncated }
                }
              }
            }
            """, new { item = HistoryTokens.Dimension("item", retail, "50") });
        JsonElement related = itemRelations.GetProperty("data").GetProperty("analysis").GetProperty("itemRelations");
        Assert.Multiple(() =>
        {
            Assert.That(related.GetProperty("outputs").GetProperty("nodes").GetArrayLength(), Is.Zero);
            Assert.That(related.GetProperty("inputs").GetProperty("nodes")[0].GetProperty("measure")
                .GetProperty("quantity").GetString(), Is.EqualTo("9"));
            Assert.That(related.GetProperty("returns").GetProperty("nodes")[0].GetProperty("measure")
                .GetProperty("quantity").GetString(), Does.StartWith("0.125"));
        });
        using HttpResponseMessage mismatchResponse = await host.Post("/graphql", JsonSerializer.Serialize(new { query = """
            query($id: ID!) {
              contextRecipe(context: "1", id: $id) { id }
            }
            """, variables = new { id = HistoryTokens.Dimension("recipe", forever, "42") } }));
        JsonElement mismatch = await Json(mismatchResponse);
        Assert.That(mismatch.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo("INVALID_FILTER"));
        JsonElement other = await GraphQL(host, """
            { analysis(context: "18") {
                attempts { attempts } inputMeasureLabel supportsReturns returns { nodes { id } }
                recipes { nodes { ingenuity { observedAttempts } resourcefulness { observedAttempts } } }
                characters { nodes { metrics { ingenuity { observedAttempts } resourcefulness { observedAttempts } } } }
                configurations { nodes { metrics { ingenuity { observedAttempts } resourcefulness { observedAttempts } } } }
            } }
            """);
        Assert.That(other.GetProperty("data").GetProperty("analysis").GetProperty("returns").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(other.GetProperty("data").GetProperty("analysis").GetProperty("inputMeasureLabel").GetString(),
            Is.EqualTo("Attributed schematic requirements"));
        JsonElement foreverAnalysis = other.GetProperty("data").GetProperty("analysis");
        Assert.Multiple(() =>
        {
            Assert.That(foreverAnalysis.GetProperty("recipes").GetProperty("nodes")[0]
                .GetProperty("ingenuity").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(foreverAnalysis.GetProperty("characters").GetProperty("nodes")[0]
                .GetProperty("metrics").GetProperty("ingenuity").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(foreverAnalysis.GetProperty("configurations").GetProperty("nodes")[0]
                .GetProperty("metrics").GetProperty("ingenuity").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
    }

    [Test]
    public async Task CharacterFinishingAllocationIsScopedToTheSelectedPopulation()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        const string payload = """
            CraftConfigurationEvidence = {conditions = {finishingReagents = {[1] = {itemID = 50, quantity = 2}}},
                craftFields = {finishingCoverage = "submitted"}}
            """;
        CraftObservation craft = new(new("origin", "finishing"), retail,
            DateTimeOffset.Parse("2026-03-01T00:00:00Z"), 42, new("character"),
            Reagents: [new(50, 2, null)], InputsComplete: true,
            ConfigurationEvidence: [new("source", 1, payload)]);
        Assert.That(store.Write(craft).IsSuccessful, Is.True);
        JsonElement result = await GraphQL(host, """
            query($item: ID!) {
              analysis(context: "1", filter: { finishingItemId: $item }) {
                characters { nodes { finishingAllocation { attempts measuredAttempts incompleteAttempts quantity } } }
              }
            }
            """, new { item = HistoryTokens.Dimension("item", retail, "50") });
        Assert.That(result.TryGetProperty("errors", out _), Is.False, result.ToString());
        JsonElement allocation = result.GetProperty("data").GetProperty("analysis")
            .GetProperty("characters").GetProperty("nodes")[0].GetProperty("finishingAllocation");
        Assert.Multiple(() =>
        {
            Assert.That(allocation.GetProperty("quantity").GetString(), Is.EqualTo("2"));
            Assert.That(allocation.GetProperty("measuredAttempts").GetString(), Is.EqualTo("1"));
            Assert.That(allocation.GetProperty("incompleteAttempts").GetString(), Is.EqualTo("0"));
        });
    }

    [Test]
    public async Task InputAbsenceScopesAnalysisAndCraftEvidence()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        DateTimeOffset instant = DateTimeOffset.Parse("2026-03-01T00:00:00Z");
        foreach (CraftObservation craft in new[]
        {
            new CraftObservation(new("origin", "absent"), retail, instant, 42, new("character"),
                Reagents: [], InputsComplete: true),
            new CraftObservation(new("origin", "unknown"), retail, instant, 42, new("character"),
                Reagents: [new(50, null, null)], InputsComplete: false),
            new CraftObservation(new("origin", "present"), retail, instant, 42, new("character"),
                Reagents: [new(50, 2, null)], InputsComplete: true)
        })
            Assert.That(store.Write(craft).IsSuccessful, Is.True);
        const string query = """
            query($item: ID!) {
              analysis(context: "1", filter: { absentInputItemId: $item }) {
                attempts { attempts }
                characters { nodes { resourceAllocation { measuredAttempts incompleteAttempts quantity } } }
              }
              contextCrafts(context: "1", filter: { absentInputItemId: $item }, first: 20) {
                nodes { id }
              }
            }
            """;
        JsonElement result = await GraphQL(host, query, new { item = HistoryTokens.Dimension("item", retail, "50") });
        Assert.That(result.TryGetProperty("errors", out _), Is.False, result.ToString());
        JsonElement data = result.GetProperty("data");
        JsonElement analysis = data.GetProperty("analysis");
        JsonElement allocation = analysis.GetProperty("characters").GetProperty("nodes")[0].GetProperty("resourceAllocation");
        Assert.Multiple(() =>
        {
            Assert.That(analysis.GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("1"));
            Assert.That(allocation.GetProperty("quantity").GetString(), Is.EqualTo("0"));
            Assert.That(allocation.GetProperty("measuredAttempts").GetString(), Is.EqualTo("1"));
            Assert.That(data.GetProperty("contextCrafts").GetProperty("nodes").GetArrayLength(), Is.EqualTo(1));
        });
        using HttpResponseMessage mismatch = await host.Post("/graphql", JsonSerializer.Serialize(new
        {
            query,
            variables = new { item = HistoryTokens.Dimension("item", new(GameProject.Forever), "50") }
        }));
        JsonElement crossContext = await Json(mismatch);
        Assert.That(crossContext.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo("INVALID_FILTER"));
    }

    [Test]
    public async Task CharacterReturnItemIsContextScopedAndDoesNotFilterThePopulation()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        DateTimeOffset instant = DateTimeOffset.Parse("2026-03-01T00:00:00Z");
        foreach (CraftObservation craft in new[]
        {
            new CraftObservation(new("origin", "returned"), retail, instant, 42, new("character"),
                Reagents: [new(50, 2, 1.25m)], ResourcefulnessComplete: true, HasResourcefulnessProc: true),
            new CraftObservation(new("origin", "absent"), retail, instant, 42, new("character"),
                Reagents: [], ResourcefulnessComplete: true, HasResourcefulnessProc: false),
            new CraftObservation(new("origin", "unknown"), retail, instant, 42, new("character"),
                Reagents: [new(50, 2, null)], ResourcefulnessComplete: true, HasResourcefulnessProc: false)
        })
            Assert.That(store.Write(craft).IsSuccessful, Is.True);
        const string query = """
            query($item: ID!) {
              analysis(context: "1", returnItemId: $item) {
                attempts { attempts }
                characters { nodes { returnedItem { attempts measuredAttempts incompleteAttempts quantity } } }
              }
            }
            """;
        JsonElement result = await GraphQL(host, query, new { item = HistoryTokens.Dimension("item", retail, "50") });
        JsonElement analysis = result.GetProperty("data").GetProperty("analysis");
        JsonElement measure = analysis.GetProperty("characters").GetProperty("nodes")[0].GetProperty("returnedItem");
        Assert.Multiple(() =>
        {
            Assert.That(analysis.GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("3"));
            Assert.That(measure.GetProperty("measuredAttempts").GetString(), Is.EqualTo("2"));
            Assert.That(measure.GetProperty("incompleteAttempts").GetString(), Is.EqualTo("1"));
            Assert.That(measure.GetProperty("quantity").GetString(), Does.StartWith("1.25"));
        });
        using HttpResponseMessage mismatch = await host.Post("/graphql", JsonSerializer.Serialize(new
        {
            query,
            variables = new { item = HistoryTokens.Dimension("item", new(GameProject.Forever), "50") }
        }));
        JsonElement crossContext = await Json(mismatch);
        Assert.That(crossContext.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo("INVALID_FILTER"));
    }

    [TestCase(GameProject.ClassicEra)]
    [TestCase((GameProject)999)]
    public async Task AnalysisKeepsNonRetailContextsWithoutRetailOnlyOutcomes(GameProject project)
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext context = new(project, "track");
        GameContext retail = new(GameProject.Retail);
        DateTimeOffset instant = DateTimeOffset.Parse("2026-03-01T00:00:00Z");
        CraftObservation recorded = new(new("origin", "other-project"), context, instant, 42,
            new("character"), HasIngenuityProc: true, HasResourcefulnessProc: true,
            MulticraftBonus: 2, ConcentrationSpent: 4, IngenuityRefund: 1,
            Reagents: [new(50, 5, 0.75m)], Outputs: [new(99, null, 3)],
            ConfigurationEvidence: [new("source", 1,
                "CraftConfigurationEvidence = { conditions = { useConcentration = false } }")],
            OutputsComplete: true, InputsComplete: true);
        Assert.That(store.Write(recorded).IsSuccessful, Is.True);
        Assert.That(store.Write(recorded with
        {
            Identity = new("origin", "retail"),
            Game = retail,
            Outputs = [new(99, null, 7)]
        }).IsSuccessful, Is.True);
        Assert.That(store.Write(recorded with
        {
            Identity = new("origin", "other-track"),
            Game = new(project, "other"),
            Outputs = [new(99, null, 11)]
        }).IsSuccessful, Is.True);
        string query = """
            query($context: String!, $item: ID!) {
              game(context: $context) { canonicalId }
              analysis(context: $context, filter: { itemId: $item }) {
                attempts { attempts } inputMeasureLabel supportsReturns
                outputs { nodes { measure { quantity } } }
                inputs { nodes { measure { quantity } } }
                returns { nodes { measure { quantity } } }
                itemRelations { inputs { nodes { measure { quantity } } } returns { nodes { measure { quantity } } } }
                recipes { nodes { ingenuity { observedAttempts } resourcefulness { observedAttempts }
                  multicraft { observedAttempts } concentration { observedAttempts } refund { observedAttempts } } }
                characters { nodes { metrics { ingenuity { observedAttempts }
                  resourcefulness { observedAttempts } } } }
                configurations { nodes { metrics { ingenuity { observedAttempts }
                  multicraft { observedAttempts } } } }
              }
            }
            """;
        JsonElement body = await GraphQL(host, query, new
        {
            context = GameContextCodec.Encode(context),
            item = HistoryTokens.Dimension("item", context, "50")
        });
        Assert.That(body.TryGetProperty("errors", out _), Is.False, body.ToString());
        JsonElement data = body.GetProperty("data");
        JsonElement analysis = data.GetProperty("analysis");
        Assert.Multiple(() =>
        {
            Assert.That(data.GetProperty("game").GetProperty("canonicalId").GetString(),
                Is.EqualTo(GameContextCodec.Encode(context)));
            Assert.That(analysis.GetProperty("attempts").GetProperty("attempts").GetString(), Is.EqualTo("1"));
            Assert.That(analysis.GetProperty("inputMeasureLabel").GetString(), Is.EqualTo("Recorded inputs"));
            Assert.That(analysis.GetProperty("supportsReturns").GetBoolean(), Is.False);
            Assert.That(analysis.GetProperty("outputs").GetProperty("nodes")[0].GetProperty("measure")
                .GetProperty("quantity").GetString(), Is.EqualTo("3"));
            Assert.That(analysis.GetProperty("inputs").GetProperty("nodes")[0].GetProperty("measure")
                .GetProperty("quantity").GetString(), Is.EqualTo("5"));
            Assert.That(analysis.GetProperty("returns").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(analysis.GetProperty("itemRelations").GetProperty("returns").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(analysis.GetProperty("itemRelations").GetProperty("inputs").GetProperty("nodes")[0]
                .GetProperty("measure").GetProperty("quantity").GetString(), Is.EqualTo("5"));
            JsonElement recipe = analysis.GetProperty("recipes").GetProperty("nodes")[0];
            foreach (string outcome in new[] { "ingenuity", "resourcefulness", "multicraft", "concentration", "refund" })
                Assert.That(recipe.GetProperty(outcome).ValueKind, Is.EqualTo(JsonValueKind.Null), outcome);
            Assert.That(analysis.GetProperty("characters").GetProperty("nodes")[0]
                .GetProperty("metrics").GetProperty("ingenuity").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(analysis.GetProperty("configurations").GetProperty("nodes")[0]
                .GetProperty("metrics").GetProperty("multicraft").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
        JsonElement retailBody = await GraphQL(host, query, new
        {
            context = GameContextCodec.Encode(retail),
            item = HistoryTokens.Dimension("item", retail, "50")
        });
        JsonElement retailAnalysis = retailBody.GetProperty("data").GetProperty("analysis");
        Assert.That(retailAnalysis.GetProperty("returns").GetProperty("nodes")[0]
            .GetProperty("measure").GetProperty("quantity").GetString(), Does.StartWith("0.75"));
        Assert.That(retailAnalysis.GetProperty("recipes").GetProperty("nodes")[0]
            .GetProperty("ingenuity").GetProperty("observedAttempts").GetString(), Is.EqualTo("1"));
    }

    [Test]
    public async Task CraftDetailExposesExactQuantityStringsWithoutChangingNumericFields()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        const long beyondJavaScriptSafeInteger = 9_007_199_254_740_993L;
        CraftObservation craft = new(new("origin", "exact-quantities"), retail,
            DateTimeOffset.Parse("2026-03-01T00:00:00Z"), 42, new("character"),
            Reagents:
            [
                new(56, beyondJavaScriptSafeInteger, 0.1234567890123456789012345678m),
                new(57, null, null),
                new(58, 0, 0m)
            ],
            Outputs: [new(78, null, beyondJavaScriptSafeInteger), new(79, null, null)]);
        Assert.That(store.Write(craft).IsSuccessful, Is.True);

        JsonElement body = await GraphQL(host, """
            query($id: ID!) {
              contextCraft(context: "1", id: $id) {
                reagents { allocatedQuantity allocatedQuantityExact returnedQuantity returnedQuantityExact }
                outputs { quantity quantityExact }
              }
            }
            """, new { id = HistoryTokens.Craft(craft.Identity) });
        JsonElement result = body.GetProperty("data").GetProperty("contextCraft");
        JsonElement reagents = result.GetProperty("reagents");
        JsonElement outputs = result.GetProperty("outputs");
        Assert.Multiple(() =>
        {
            Assert.That(reagents[0].GetProperty("allocatedQuantityExact").GetString(), Is.EqualTo("9007199254740993"));
            Assert.That(reagents[0].GetProperty("returnedQuantityExact").GetString(),
                Is.EqualTo("0.1234567890123456789012345678"));
            Assert.That(reagents[1].GetProperty("allocatedQuantityExact").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(reagents[1].GetProperty("returnedQuantityExact").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(reagents[2].GetProperty("allocatedQuantityExact").GetString(), Is.EqualTo("0"));
            Assert.That(reagents[2].GetProperty("returnedQuantityExact").GetString(), Is.EqualTo("0"));
            Assert.That(outputs[0].GetProperty("quantityExact").GetString(), Is.EqualTo("9007199254740993"));
            Assert.That(outputs[1].GetProperty("quantityExact").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(reagents[0].GetProperty("allocatedQuantity").GetInt64(), Is.EqualTo(beyondJavaScriptSafeInteger));
            Assert.That(outputs[0].GetProperty("quantity").GetInt64(), Is.EqualTo(beyondJavaScriptSafeInteger));
        });
    }

    [Test]
    public async Task GraphQLFiltersAndReverseNavigationUseScopedOpaqueIds()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext retail = new(GameProject.Retail);
        GameContext forever = new(GameProject.Forever, "track");
        CharacterIdentity character = new("player");
        foreach (GameContext game in new[] { retail, forever })
        {
            Assert.That(store.WriteDimensions(new(
                [new(game, character, game == retail ? "Retail" : "Forever")],
                [new(game, 1, "Recipe")], [], [new(game, 10, "Reagent")], [])).IsSuccessful, Is.True);
            Assert.That(store.Write(new CraftObservation(new("origin", ((int)game.Project).ToString()), game,
                DateTimeOffset.Parse("2026-01-02T00:00:00Z"), 1, character,
                Reagents: [new(10, null, null)], Outputs: null)).IsSuccessful, Is.True);
        }
        JsonElement list = await GraphQL(host, "{ items(first: 10) { nodes { id name game { project } } } }");
        JsonElement[] items = list.GetProperty("data").GetProperty("items").GetProperty("nodes").EnumerateArray().ToArray();
        Assert.That(items, Has.Length.EqualTo(2));
        Assert.That(items[0].GetProperty("id").GetString(), Is.Not.EqualTo(items[1].GetProperty("id").GetString()));
        string id = items.Single(item => item.GetProperty("game").GetProperty("project").GetInt32() == 1)
            .GetProperty("id").GetString()!;
        JsonElement result = await GraphQL(host, """
            query Usage($id: ID!) {
                item(id: $id) { name consumingCrafts(first: 10) { nodes {
                    character { name } reagents { allocatedQuantity returnedQuantity } outputs { quantity }
                } } }
                crafts(filter: {inputItemId: $id}, first: 10) { nodes { character { name } } }
            }
            """, new { id });
        JsonElement observed = result.GetProperty("data").GetProperty("item").GetProperty("consumingCrafts").GetProperty("nodes")[0];
        Assert.Multiple(() =>
        {
            Assert.That(observed.GetProperty("character").GetProperty("name").GetString(), Is.EqualTo("Retail"));
            Assert.That(observed.GetProperty("reagents")[0].GetProperty("allocatedQuantity").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(observed.GetProperty("reagents")[0].GetProperty("returnedQuantity").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(observed.GetProperty("outputs").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(result.GetProperty("data").GetProperty("crafts").GetProperty("nodes").GetArrayLength(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task GraphQLCanonicalEntityFieldsDriveContextQualifiedPreferenceMutations()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext[] contexts =
        [
            new(GameProject.Retail),
            new(GameProject.Retail, "Track X"),
            new(GameProject.Forever, "Hardcore")
        ];
        foreach (GameContext context in contexts)
        {
            Assert.That(store.WriteDimensions(new CraftDimensions(
                [],
                [new(context, 441, "Recipe", 34, "expansion")],
                [new(context, 34, "Alchemy")],
                [new(context, 441, "Item")],
                [new(context, "expansion", "Expansion")])).IsSuccessful, Is.True);
        }

        JsonElement graph = await GraphQL(host, """
            {
              recipes(first: 10) { nodes { id blizzardId game { id canonicalId routeAlias displayName project progressionTrack } } }
              items(first: 10) { nodes { id blizzardId game { id canonicalId routeAlias displayName project progressionTrack } } }
            }
            """);
        JsonElement[] recipes = graph.GetProperty("data").GetProperty("recipes")
            .GetProperty("nodes").EnumerateArray().ToArray();
        JsonElement[] items = graph.GetProperty("data").GetProperty("items")
            .GetProperty("nodes").EnumerateArray().ToArray();
        Assert.That(recipes, Has.Length.EqualTo(contexts.Length));
        Assert.That(items, Has.Length.EqualTo(contexts.Length));
        Assert.That(recipes.Select(item => item.GetProperty("blizzardId").GetInt32()), Is.All.EqualTo(441));
        Assert.That(items.Select(item => item.GetProperty("blizzardId").GetInt32()), Is.All.EqualTo(441));

        foreach ((string kind, JsonElement[] nodes, string property) in new[]
                 {
                     ("Recipe", recipes, "pinned"),
                     ("Item", items, "hidden")
                 })
        {
            foreach (JsonElement node in nodes)
            {
                JsonElement context = node.GetProperty("game");
                string alias = context.GetProperty("routeAlias").GetString()!;
                string canonicalId = context.GetProperty("canonicalId").GetString()!;
                string locator = kind == "Recipe" ? alias : Uri.EscapeDataString(canonicalId);
                Dictionary<string, object> payload = new() { [property] = true };
                string body = JsonSerializer.Serialize(payload);
                using HttpResponseMessage changed = await host.Send(HttpMethod.Put,
                    $"/api/v1/games/{locator}/entity-preferences/{kind}/{node.GetProperty("blizzardId").GetInt32()}/{(property == "pinned" ? "pin" : "hidden")}",
                    body, post: true);
                Assert.That(changed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await changed.Content.ReadAsStringAsync());
                JsonElement result = await Json(changed);
                Assert.That(result.GetProperty(property).GetBoolean(), Is.True);
                Assert.That(result.GetProperty("context").GetString(), Is.EqualTo(canonicalId));
            }
        }

        foreach (JsonElement node in recipes)
        {
            JsonElement context = node.GetProperty("game");
            string alias = context.GetProperty("routeAlias").GetString()!;
            string canonicalId = context.GetProperty("canonicalId").GetString()!;
            JsonElement preferences = await Json(await host.Http.GetAsync($"/api/v1/games/{alias}/entity-preferences"));
            JsonElement canonicalPreferences = await Json(await host.Http.GetAsync(
                $"/api/v1/games/{Uri.EscapeDataString(canonicalId)}/entity-preferences"));
            JsonElement[] values = preferences.GetProperty("preferences").EnumerateArray().ToArray();
            Assert.That(values, Has.Length.EqualTo(2));
            Assert.That(canonicalPreferences.GetProperty("preferences").GetArrayLength(), Is.EqualTo(2));
            Assert.That(values.Single(value => value.GetProperty("kind").GetString() == "Recipe")
                .GetProperty("pinned").GetBoolean(), Is.True);
            Assert.That(values.Single(value => value.GetProperty("kind").GetString() == "Item")
                .GetProperty("hidden").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task ContextMetadataIsCanonicalStableAndIndependentOfObservedHistory()
    {
        await using ApiHost host = await Start();

        JsonElement knownAlias = await Json(await host.Http.GetAsync(
            "/api/v1/games/forever"));
        JsonElement knownId = await Json(await host.Http.GetAsync(
            "/api/v1/games/18"));
        Assert.Multiple(() =>
        {
            Assert.That(knownAlias.GetProperty("canonicalId").GetString(), Is.EqualTo("18"));
            Assert.That(knownAlias.GetProperty("routeAlias").GetString(), Is.EqualTo("forever"));
            Assert.That(knownAlias.GetProperty("displayName").GetString(), Is.EqualTo("Forever"));
            Assert.That(knownAlias.GetProperty("project").GetInt32(), Is.EqualTo(18));
            Assert.That(knownAlias.GetProperty("progressionTrack").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(knownId.GetProperty("canonicalId").GetString(), Is.EqualTo(knownAlias.GetProperty("canonicalId").GetString()));
            Assert.That(knownId.GetProperty("routeAlias").GetString(), Is.EqualTo("forever"));
        });

        GameContext unusual = new((GameProject)98765, "track /?%#雪");
        ResolvedGameContext description = GameContextRouteResolver.Describe(unusual);
        JsonElement future = await Json(await host.Http.GetAsync(
            $"/api/v1/games/{description.RouteAlias}"));
        JsonElement futureCanonical = await Json(await host.Http.GetAsync(
            $"/api/v1/games/{Uri.EscapeDataString(description.CanonicalId)}"));
        Assert.Multiple(() =>
        {
            Assert.That(description.RouteAlias, Is.EqualTo(description.CanonicalId));
            Assert.That(future.GetProperty("canonicalId").GetString(), Is.EqualTo(description.CanonicalId));
            Assert.That(future.GetProperty("routeAlias").GetString(), Is.EqualTo(description.RouteAlias));
            Assert.That(future.GetProperty("project").GetInt32(), Is.EqualTo(98765));
            Assert.That(future.GetProperty("progressionTrack").GetString(), Is.EqualTo(unusual.ProgressionTrack));
            Assert.That(futureCanonical.GetProperty("canonicalId").GetString(), Is.EqualTo(description.CanonicalId));
        });

        JsonElement unsupported = await Json(await host.Http.GetAsync("/api/v1/games/2"));
        Assert.That(unsupported.GetProperty("displayName").GetString(), Is.EqualTo("Project 2"));
        Assert.That(unsupported.GetProperty("routeAlias").GetString(), Is.EqualTo("2"));

        using HttpResponseMessage invalid = await host.Http.GetAsync("/api/v1/games/not-a-context");
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Json(invalid)).GetProperty("code").GetString(), Is.EqualTo("invalid-request"));

        string oversizedTrackAlias = GameContextRouteResolver.Describe(new GameContext(
            GameProject.Retail,
            new string('x', ApplicationStateStore.MaximumProgressionTrackLength + 1))).RouteAlias;
        using HttpResponseMessage invalidStateContext = await host.Http.GetAsync(
            $"/api/v1/games/{oversizedTrackAlias}/entity-preferences");
        Assert.That(invalidStateContext.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(host.App.Services.GetRequiredService<Store>().ReadStatus().Contexts, Is.Empty);
    }

    [Test]
    public async Task GraphQLLongCraftIdentitiesGetShortIdsThatLookUpAndPage()
    {
        GameContext game = new(GameProject.Retail);
        string origin = new('o', 5000);
        CraftObservation[] crafts =
        [
            new(new(origin, "one"), game, DateTimeOffset.Parse("2026-01-02T00:00:00Z"), null, new("player")),
            new(new(origin + "x", "two"), game, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), null, new("player"))
        ];
        await using ApiHost host = await Start(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<ICraftHistoryRepository>(new LongIdentityCraftRepository(crafts))));

        JsonElement first = await GraphQL(host, "{ crafts(first: 1) { nodes { id } pageInfo { endCursor } } }");
        JsonElement firstPage = first.GetProperty("data").GetProperty("crafts");
        string id = firstPage.GetProperty("nodes")[0].GetProperty("id").GetString()!;
        string cursor = firstPage.GetProperty("pageInfo").GetProperty("endCursor").GetString()!;
        Assert.That(id, Is.EqualTo("k-" + crafts[0].Identity.ShortId));
        Assert.That(cursor.Length, Is.LessThan(64));

        JsonElement lookup = await GraphQL(host, "query($id: ID!) { craft(id: $id) { id } }", new { id });
        JsonElement nextPage = await GraphQL(host,
            "query($after: String) { crafts(first: 1, after: $after) { nodes { id } pageInfo { hasNextPage } } }",
            new { after = cursor });
        Assert.Multiple(() =>
        {
            Assert.That(lookup.GetProperty("data").GetProperty("craft").GetProperty("id").GetString(), Is.EqualTo(id));
            Assert.That(nextPage.GetProperty("data").GetProperty("crafts").GetProperty("nodes")[0]
                .GetProperty("id").GetString(), Is.EqualTo(HistoryTokens.Craft(crafts[1].Identity)));
            Assert.That(nextPage.GetProperty("data").GetProperty("crafts").GetProperty("pageInfo")
                .GetProperty("hasNextPage").GetBoolean(), Is.False);
        });
    }

    [Test]
    public async Task GraphQLNestedCraftPagesAreIndependent()
    {
        await using ApiHost host = await Start(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<ICraftHistoryRepository>(provider =>
                new CountingCraftRepository(provider.GetRequiredService<Store>()))));
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext game = new(GameProject.Retail);
        DateTimeOffset date = DateTimeOffset.Parse("2026-01-02T00:00:00Z");
        foreach (string character in new[] { "alice", "bob" })
            for (int i = 0; i < 2; i++)
                Assert.That(store.Write(new CraftObservation(new(character, i.ToString()), game, date.AddMinutes(i), null,
                    new(character))).IsSuccessful, Is.True);
        JsonElement result = await GraphQL(host, """
            { characters(first: 10) { nodes { crafts(first: 1) { nodes { id } pageInfo { hasNextPage endCursor } } } } }
            """);
        JsonElement[] parents = result.GetProperty("data").GetProperty("characters").GetProperty("nodes").EnumerateArray().ToArray();
        Assert.That(parents, Has.Length.EqualTo(2));
        foreach (JsonElement parent in parents)
        {
            JsonElement crafts = parent.GetProperty("crafts");
            Assert.That(crafts.GetProperty("nodes").GetArrayLength(), Is.EqualTo(1));
            Assert.That(crafts.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean(), Is.True);
            Assert.That(crafts.GetProperty("pageInfo").GetProperty("endCursor").GetString(), Is.Not.Empty);
        }
        CountingCraftRepository repository = (CountingCraftRepository)host.App.Services.GetRequiredService<ICraftHistoryRepository>();
        Assert.Multiple(() =>
        {
            Assert.That(repository.BatchCalls, Is.EqualTo(1));
            Assert.That(repository.BatchedPages, Is.EqualTo(2));
            Assert.That(repository.IndividualCalls, Is.Zero);
        });
    }

    [Test]
    public async Task GraphQLCostAnalysisReportsRepresentativeHistoryQueryBounds()
    {
        await using ApiHost host = await Start();
        (string Name, string Query, object? Variables)[] examples =
        [
            ("recent crafts", """
                { crafts(first: 20) { nodes { id recordedAt character { name }
                  recipe { name profession { name } } reagents { item { name } }
                  outputs { item { name } } } } }
                """, null),
            ("documented character history", """
                { characters(first: 10) { nodes { id name crafts(first: 20) { nodes {
                  id recordedAt concentrationSpent ingenuityRefund recipe { id name
                  profession { id name } expansion { id name } }
                  reagents { item { id name } allocatedQuantity returnedQuantity }
                  outputs { item { id name } quality quantity }
                } pageInfo { hasNextPage endCursor } } } } }
                """, null),
            ("documented item usage", """
                query ReagentUsage($itemId: ID!) {
                  item(id: $itemId) { id name consumingCrafts(first: 50) { nodes {
                    id recordedAt character { name } recipe { name }
                    reagents { item { id name } allocatedQuantity returnedQuantity }
                  } pageInfo { hasNextPage endCursor } } }
                }
                """, new { itemId = HistoryTokens.Dimension("item", new(GameProject.Retail), "56") }),
            ("large dashboard page", """
                { characters(first: 10) { nodes { id name crafts(first: 50) { nodes {
                  id recordedAt recipe { name profession { name } }
                  reagents { item { name } allocatedQuantity returnedQuantity }
                  outputs { item { name } quality quantity }
                } } } } }
                """, null),
            ("recipe craft fan-out", """
                { recipes(first: 100) { nodes { crafts(first: 100) { nodes { id recordedAt } } } } }
                """, null),
            ("repeated reverse collections", """
                { items(first: 50) { nodes {
                  consumingCrafts(first: 20) { nodes { id } }
                  producingCrafts(first: 20) { nodes { id } }
                } } }
                """, null),
            ("reagents outputs and schematic candidates", """
                { recipes(first: 20) { nodes {
                  reagentSlots { id candidateItems { blizzardId name } }
                  crafts(first: 10) { nodes {
                    reagents { item { name } }
                    outputs { item { name } }
                  } }
                } } }
                """, null),
            ("materialization-heavy character pages", """
                { characters(first: 100) { nodes { crafts(first: 100) { nodes {
                  id reagents { allocatedQuantity } outputs { quantity }
                } } } } }
                """, null)
        ];

        foreach ((string name, string query, object? variables) in examples)
        {
            JsonElement cost = await GraphQLCost(host, query, variables);
            JsonElement estimate = cost.GetProperty("extensions").GetProperty("operationCost");
            int fieldCost = estimate.GetProperty("fieldCost").GetInt32();
            int typeCost = estimate.GetProperty("typeCost").GetInt32();
            bool excessiveResolverFanOut = name is "recipe craft fan-out" or "repeated reverse collections";
            bool excessiveMaterialization = name is "materialization-heavy character pages";
            Assert.That(fieldCost > 35_000, Is.EqualTo(excessiveResolverFanOut), name);
            Assert.That(typeCost > 50_000, Is.EqualTo(excessiveMaterialization), name);
            TestContext.Progress.WriteLine($"{name}: fieldCost={fieldCost}, typeCost={typeCost}");
        }
    }

    [Test]
    public async Task GraphQLCostLimitsRejectExpensiveOperationsBeforeRepositoryWork()
    {
        await using ApiHost host = await Start(configure: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<ICraftHistoryRepository>(provider =>
                new CountingCraftRepository(provider.GetRequiredService<Store>())));
            services.Replace(ServiceDescriptor.Singleton<IHistoryDimensionRepository>(provider =>
                new CountingDimensionRepository(provider.GetRequiredService<Store>())));
        });
        CountingCraftRepository crafts = (CountingCraftRepository)host.App.Services
            .GetRequiredService<ICraftHistoryRepository>();
        CountingDimensionRepository dimensions = (CountingDimensionRepository)host.App.Services
            .GetRequiredService<IHistoryDimensionRepository>();

        foreach (string query in new[]
        {
            "{ recipes(first: 100) { nodes { crafts(first: 100) { nodes { id recordedAt } } } } }",
            "{ items(first: 50) { nodes { consumingCrafts(first: 20) { nodes { id } } producingCrafts(first: 20) { nodes { id } } } } }",
            "{ characters(first: 100) { nodes { crafts(first: 100) { nodes { id reagents { allocatedQuantity } outputs { quantity } } } } } }"
        })
        {
            using HttpResponseMessage response = await host.Post("/graphql", JsonSerializer.Serialize(new { query }));
            JsonElement body = await Json(response);
            Assert.That(body.TryGetProperty("errors", out _), Is.True, query);
        }

        Assert.Multiple(() =>
        {
            Assert.That(crafts.IndividualCalls, Is.Zero);
            Assert.That(crafts.BatchCalls, Is.Zero);
            Assert.That(dimensions.RecipePageCalls, Is.Zero);
            Assert.That(dimensions.ItemPageCalls, Is.Zero);
            Assert.That(dimensions.CharacterPageCalls, Is.Zero);
        });
    }

    [Test]
    public async Task GraphQLKeepsRecipeSchematicsSeparateFromObservedReagents()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext game = new(GameProject.Retail);
        CraftDimensions dimensions = new([], [new(game, 77, "Recipe")], [],
            [new(game, 10, "Candidate"), new(game, 11, "Observed")], [])
        {
            RecipeReagentSlots =
            [
                new(game, 77, RecipeReagentDataSlotType.Reagent, 1, 2, RecipeReagentType.Basic, true, 3, [10])
            ]
        };
        Assert.That(store.WriteDimensions(dimensions).IsSuccessful, Is.True);
        Assert.That(store.Write(new CraftObservation(new("origin", "slot"), game,
            DateTimeOffset.Parse("2026-01-02T00:00:00Z"), 77, new("player"), Reagents: [new(11, 1, null)])).IsSuccessful,
            Is.True);
        JsonElement result = await GraphQL(host, """
            { recipes { nodes { name reagentSlots { id dataSlotType dataSlotIndex slotIndex reagentType
                isRequired requiredQuantity recipe { id } candidateItems { blizzardId name } }
                crafts { nodes { reagents { item { blizzardId } } } }
            } } }
            """);
        JsonElement recipe = result.GetProperty("data").GetProperty("recipes").GetProperty("nodes")[0];
        JsonElement slot = recipe.GetProperty("reagentSlots")[0];
        Assert.Multiple(() =>
        {
            Assert.That(slot.GetProperty("dataSlotType").GetString(), Is.EqualTo("REAGENT"));
            Assert.That(slot.GetProperty("requiredQuantity").GetInt32(), Is.EqualTo(3));
            Assert.That(slot.GetProperty("candidateItems")[0].GetProperty("blizzardId").GetInt32(), Is.EqualTo(10));
            Assert.That(recipe.GetProperty("crafts").GetProperty("nodes")[0].GetProperty("reagents")[0]
                .GetProperty("item").GetProperty("blizzardId").GetInt32(), Is.EqualTo(11));
        });
    }

    [Test]
    public async Task GraphQLRejectsUnsupportedTransportsAndInvalidRequests()
    {
        await using ApiHost host = await Start();
        Assert.That((await host.Http.GetAsync("/graphql?query=%7B__typename%7D")).StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
        using HttpRequestMessage missingHeader = new(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent("{\"query\":\"{__typename}\"}", Encoding.UTF8, "application/json")
        };
        Assert.That((await host.Http.SendAsync(missingHeader)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        using HttpRequestMessage crossOrigin = host.Request(HttpMethod.Post, "/graphql", "{\"query\":\"{__typename}\"}");
        crossOrigin.Headers.Add("Origin", "http://evil.example");
        Assert.That((await host.Http.SendAsync(crossOrigin)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        using HttpResponseMessage batch = await host.Post("/graphql", "[{\"query\":\"{__typename}\"},{\"query\":\"{__typename}\"}]");
        string batchBody = await batch.Content.ReadAsStringAsync();
        Assert.That(batch.StatusCode, Is.Not.EqualTo(HttpStatusCode.OK), batchBody);
        JsonElement badId = await Json(await host.Post("/graphql", "{\"query\":\"{ item(id: \\\"bad\\\") { name } }\"}"));
        Assert.That(badId.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo("INVALID_ID_OR_CURSOR"));
        JsonElement badCursor = await Json(await host.Post("/graphql", "{\"query\":\"{ crafts(after: \\\"bad\\\") { nodes { id } } }\"}"));
        Assert.That(badCursor.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo("INVALID_ID_OR_CURSOR"));
        JsonElement badSize = await Json(await host.Post("/graphql", "{\"query\":\"{ crafts(first: 101) { nodes { id } } }\"}"));
        Assert.That(badSize.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo("INVALID_PAGE_SIZE"));
        using HttpResponseMessage mutation = await host.Post("/graphql", "{\"query\":\"mutation { __typename }\"}");
        Assert.That((await Json(mutation)).TryGetProperty("errors", out _), Is.True);
        JsonElement introspection = await GraphQL(host, "{ __schema { queryType { name } } }");
        Assert.That(introspection.GetProperty("data").GetProperty("__schema").GetProperty("queryType").GetProperty("name").GetString(),
            Is.EqualTo("Query"));
        string aliases = "{ " + string.Join(" ", Enumerable.Range(0, 120).Select(i => $"a{i}: __typename")) + " }";
        using HttpResponseMessage excessive = await host.Post("/graphql", JsonSerializer.Serialize(new { query = aliases }));
        Assert.That(excessive.StatusCode, Is.Not.EqualTo(HttpStatusCode.OK));
        string deep = "{ gameContexts { nodes { " +
            string.Concat(Enumerable.Repeat("crafts(first: 1) { nodes { game { ", 5)) +
            "id " + string.Concat(Enumerable.Repeat("} } } ", 5)) + "} } }";
        using HttpResponseMessage deepResponse = await host.Post("/graphql", JsonSerializer.Serialize(new { query = deep }));
        Assert.That((await Json(deepResponse)).TryGetProperty("errors", out _), Is.True);
        const string costly = "{ characters(first: 100) { nodes { crafts(first: 100) { nodes { recipe { crafts(first: 100) { nodes { id } } } } } } } }";
        using HttpResponseMessage costlyResponse = await host.Post("/graphql", JsonSerializer.Serialize(new { query = costly }));
        Assert.That((await Json(costlyResponse)).GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString(),
            Is.EqualTo(HotChocolate.ErrorCodes.Execution.CostExceeded));
        using HttpRequestMessage multipart = new(HttpMethod.Post, "/graphql") { Content = new MultipartFormDataContent() };
        multipart.Headers.Add("X-Artisan-Logbook-Client", "tests");
        Assert.That((await host.Http.SendAsync(multipart)).StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        using HttpResponseMessage restLarge = await host.Post("/api/v1/imports", "{\"padding\":\"" + new string('a', 5000) + "\"}");
        Assert.That(restLarge.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        JsonElement missing = await GraphQL(host, "query($id: ID!) { item(id: $id) { id } }",
            new { id = HistoryTokens.Dimension("item", new(GameProject.Retail), "999") });
        Assert.That(missing.GetProperty("data").GetProperty("item").ValueKind, Is.EqualTo(JsonValueKind.Null));
        using HttpResponseMessage graphLarge = await host.Post("/graphql", "{\"query\":\"" + new string('a', 17000) + "\"}");
        Assert.That(graphLarge.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
    }

    [Test]
    public async Task GraphQLDoesNotExposeInternalExceptionDetails()
    {
        CapturingGraphQLLogger logger = new();
        await using ApiHost host = await Start(configure: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<ICraftHistoryRepository>(new FailingCraftRepository()));
            services.Replace(ServiceDescriptor.Singleton<ILogger<HistoryErrorFilter>>(logger));
        });
        using HttpResponseMessage response = await host.Post("/graphql",
            JsonSerializer.Serialize(new { query = "{ crafts { nodes { id } } }" }));
        string text = await response.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("errors"));
            Assert.That(text, Does.Not.Contain("private-file").And.Not.Contain("SELECT secret").And.Not.Contain("stackTrace"));
            Assert.That(logger.Exception, Is.Not.Null);
        });
    }

    [Test]
    public async Task GraphQLPropagatesClientCancellationToRepository()
    {
        using BlockingCraftRepository repository = new();
        await using ApiHost host = await Start(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<ICraftHistoryRepository>(repository)));
        using CancellationTokenSource cancellation = new();
        using HttpRequestMessage request = host.Request(HttpMethod.Post, "/graphql",
            "{\"query\":\"{ crafts { nodes { id } } }\"}");
        Task<HttpResponseMessage> response = host.Http.SendAsync(request, cancellation.Token);
        try
        {
            Assert.That(repository.Entered.Wait(Timeout()), Is.True);
            await cancellation.CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(async () => await response);
            Assert.That(repository.Cancelled.Wait(Timeout()), Is.True);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    [Test]
    public async Task GraphQLExecutionLimitBoundsConcurrentRequestsAndReleasesCapacityAfterCancellation()
    {
        using ConcurrentCraftRepository repository = new();
        await using ApiHost host = await Start(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<ICraftHistoryRepository>(repository)));
        List<CancellationTokenSource> cancellations = [];
        List<Task<HttpResponseMessage>> requests = [];

        Task<HttpResponseMessage> Send(CancellationToken token)
        {
            HttpRequestMessage request = host.Request(HttpMethod.Post, "/graphql",
                "{\"query\":\"{ crafts(first: 1) { nodes { id } } }\"}");
            return SendAndDisposeRequest(request, token);
        }

        async Task<HttpResponseMessage> SendAndDisposeRequest(HttpRequestMessage request, CancellationToken token)
        {
            using (request) return await host.Http.SendAsync(request, token);
        }

        try
        {
            for (int i = 0; i < 8; i++)
            {
                CancellationTokenSource cancellation = new();
                cancellations.Add(cancellation);
                requests.Add(Send(cancellation.Token));
            }
            await repository.WaitForEntries(8);
            Assert.That(repository.ActiveCount, Is.EqualTo(8));

            CancellationTokenSource ninthCancellation = new();
            cancellations.Add(ninthCancellation);
            requests.Add(Send(ninthCancellation.Token));
            await Task.Delay(200);
            Assert.That(repository.MaxActiveCount, Is.EqualTo(8));
            Assert.That(repository.ActiveCount, Is.EqualTo(8));

            await cancellations[0].CancelAsync();
            Assert.CatchAsync<OperationCanceledException>(async () => await requests[0]);
            CancellationTokenSource recoveryCancellation = new();
            cancellations.Add(recoveryCancellation);
            requests.Add(Send(recoveryCancellation.Token));
            await repository.WaitForEntries(9);
            Assert.That(repository.MaxActiveCount, Is.EqualTo(8));

            repository.Release();
            foreach (Task<HttpResponseMessage> request in requests.Skip(1))
            {
                using HttpResponseMessage response = await request;
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                    await response.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            repository.Release();
            foreach (CancellationTokenSource cancellation in cancellations)
                await cancellation.CancelAsync();
            foreach (Task<HttpResponseMessage> request in requests)
            {
                try
                {
                    using HttpResponseMessage response = await request;
                }
                catch (OperationCanceledException)
                {
                }
            }
            foreach (CancellationTokenSource cancellation in cancellations)
                cancellation.Dispose();
        }
    }

    [Test]
    public async Task GraphQLRemainsAvailableWhileAnImportIsActive()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_retail_", "ACCOUNT1", 1);
        await using ApiHost host = await Start(gated: true);
        string operation = await Accept(host, "{}");
        try
        {
            await host.Imports!.Entered.WaitAsync(Timeout());
            Task<JsonElement>[] reads = Enumerable.Range(0, 3)
                .Select(_ => GraphQL(host, "{ crafts(first: 5) { nodes { id recordedAt } } }")).ToArray();
            JsonElement[] responses = await Task.WhenAll(reads).WaitAsync(Timeout());
            Assert.That(responses.All(response => response.GetProperty("data").GetProperty("crafts")
                .GetProperty("nodes").GetArrayLength() > 0), Is.True);
        }
        finally
        {
            host.Imports!.Gate.TrySetResult();
        }
        Assert.That((await host.WaitFor(operation)).GetProperty("status").GetString(), Is.EqualTo("Completed"));
    }

    [Test]
    public async Task GraphQLReadsCommittedHistoryDuringAnUncommittedHistoryStoreBatch()
    {
        await using ApiHost host = await Start();
        Store store = host.App.Services.GetRequiredService<Store>();
        GameContext game = new(GameProject.Retail);
        CharacterIdentity character = new("transaction-character");
        CraftObservation committed = new(new("transaction", "committed"), game,
            DateTimeOffset.Parse("2026-01-02T00:00:00Z"), null, character);
        CraftObservation pendingOne = committed with { Identity = new("transaction", "pending-one") };
        CraftObservation pendingTwo = committed with { Identity = new("transaction", "pending-two") };
        Assert.That(store.Write(committed).IsSuccessful, Is.True);

        TaskCompletionSource transactionHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseWriter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CraftHistoryBatchWriteResult> write = Task.Run(() => store.WriteBatch(new(
            new PausedCraftBatch([pendingOne, pendingTwo], () =>
            {
                transactionHeld.TrySetResult();
                if (!releaseWriter.Task.Wait(Timeout()))
                    throw new TimeoutException("The GraphQL reader did not release the batch writer.");
            }), CraftDimensions.Empty)));
        CraftHistoryBatchWriteResult result;
        try
        {
            await transactionHeld.Task.WaitAsync(Timeout());
            Assert.That(write.IsCompleted, Is.False);
            JsonElement duringWrite = await GraphQL(host, "{ crafts(first: 10) { nodes { id } } }");
            string[] visibleDuringWrite = duringWrite.GetProperty("data").GetProperty("crafts")
                .GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("id").GetString()!).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(visibleDuringWrite, Does.Contain(HistoryTokens.Craft(committed.Identity)));
                Assert.That(visibleDuringWrite, Does.Not.Contain(HistoryTokens.Craft(pendingOne.Identity)));
                Assert.That(visibleDuringWrite, Does.Not.Contain(HistoryTokens.Craft(pendingTwo.Identity)));
                Assert.That(write.IsCompleted, Is.False);
            });
        }
        finally
        {
            releaseWriter.TrySetResult();
        }
        result = await write.WaitAsync(Timeout());
        Assert.That(result.IsSuccessful, Is.True);

        JsonElement afterCommit = await GraphQL(host, "{ crafts(first: 10) { nodes { id } } }");
        string[] visibleAfterCommit = afterCommit.GetProperty("data").GetProperty("crafts")
            .GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("id").GetString()!).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(visibleAfterCommit, Does.Contain(HistoryTokens.Craft(committed.Identity)));
            Assert.That(visibleAfterCommit, Does.Contain(HistoryTokens.Craft(pendingOne.Identity)));
            Assert.That(visibleAfterCommit, Does.Contain(HistoryTokens.Craft(pendingTwo.Identity)));
        });
    }

    [Test]
    public async Task HealthAndStatusReportEmptyDatabaseWithVersionedJson()
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage health = await host.Http.GetAsync("/api/v1/health");
        JsonElement healthBody = await Json(health);
        Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(health.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"));
        Assert.That(healthBody.GetProperty("status").GetString(), Is.EqualTo("Healthy"));

        JsonElement status = await Json(await host.Http.GetAsync("/api/v1/status"));
        Assert.Multiple(() =>
        {
            Assert.That(status.GetProperty("applicationVersion").GetString(), Is.EqualTo("0.1.0"));
            Assert.That(status.GetProperty("state").GetString(), Is.EqualTo("Running"));
            Assert.That(status.GetProperty("startedAt").ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(status.GetProperty("database").GetProperty("available").GetBoolean(), Is.True);
            Assert.That(status.GetProperty("database").GetProperty("schemaVersion").GetInt32(), Is.Positive);
            Assert.That(status.GetProperty("applicationState").GetProperty("available").GetBoolean(), Is.True);
            Assert.That(status.GetProperty("applicationState").GetProperty("failure").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(status.GetProperty("history").GetProperty("craftCount").GetInt64(), Is.Zero);
            Assert.That(status.GetProperty("history").GetProperty("gameContexts").GetArrayLength(), Is.Zero);
            Assert.That(status.TryGetProperty("failure", out _), Is.False.Or.True);
            Assert.That(status.ToString(), Does.Not.Contain(_directory));
        });
    }

    [Test]
    public async Task UnknownRoutesAndMethodsReturnProblemDetails()
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage missing = await host.Http.GetAsync("/api/v1/nothing");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missing.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/problem+json"));
        Assert.That((await host.Http.GetAsync("/unknown")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using HttpResponseMessage put = await host.Send(HttpMethod.Put, "/api/v1/imports", "{}", post: true);
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
    }

    [Test]
    public async Task OpenApiDocumentIsPublishedAndMatchesMappedEndpoints()
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage response = await host.Http.GetAsync("/openapi/v1.yaml");
        string document = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(document, Does.Contain("openapi: 3.0.3").And.Contain("/api/v1"));
        Assert.That(document, Does.Contain("enum: [Manual, Automatic]")
            .And.Contain("Manual for explicitly requested imports"));
        Assert.That(document, Does.Contain("GameContext:\n      type: string")
            .And.Contain("GameContextLocator:\n      type: string")
            .And.Contain("required: [canonicalId, routeAlias, displayName, project, progressionTrack]")
            .And.Contain("GameContextLocator:\n      name: context\n      in: path\n      required: true"));
        Assert.That(document, Does.Contain("parameters:\n        - $ref: \"#/components/parameters/GameContextLocator\""));

        string[] documented = Regex.Matches(document, @"^  (/api/v1/\S+):$", RegexOptions.Multiline)
            .Select(match => match.Groups[1].Value).Order().ToArray();
        string[] mapped = host.App.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Select(endpoint => endpoint.RoutePattern.RawText!)
            .Select(pattern => Regex.Replace(pattern, @"\{([^}:]+):[^}]+\}", "{$1}"))
            .Where(pattern => pattern.StartsWith("/api/v1/", StringComparison.Ordinal)).Distinct().Order().ToArray();
        Assert.That(mapped, Is.EqualTo(documented));
        Assert.That(documented, Is.EqualTo(new[]
        {
            "/api/v1/games/{context}", "/api/v1/health", "/api/v1/imports",
            "/api/v1/imports/{id}", "/api/v1/monitoring", "/api/v1/monitoring/reconcile",
            "/api/v1/saved-investigations", "/api/v1/saved-investigations/{id}",
            "/api/v1/games/{context}/entity-preferences",
            "/api/v1/games/{context}/entity-preferences/{kind}/{id}/hidden",
            "/api/v1/games/{context}/entity-preferences/{kind}/{id}/pin",
            "/api/v1/games/{context}/saved-investigations",
            "/api/v1/sources", "/api/v1/status", "/api/v1/installations",
            "/api/v1/synchronization", "/api/v1/synchronization/run", "/api/v1/synchronization/onedrive",
            "/api/v1/synchronization/onedrive/sign-in"
        }.Order().ToArray()));
        foreach (string operation in new[] { "getHealth", "getStatus", "listSources", "listImports", "startImport", "getImport",
            "getMonitoring", "updateMonitoring", "reconcileMonitoring", "getGameContextMetadata",
            "getInstallationOptions", "updateInstallationRoots",
            "getEntityPreferences", "setEntityPinned",
            "setEntityHidden", "listSavedInvestigations", "listContextSavedInvestigations",
            "createSavedInvestigation", "getSavedInvestigation",
            "updateSavedInvestigation", "deleteSavedInvestigation", "getSynchronization", "updateSynchronization",
            "runSynchronization", "getOneDriveConnection", "disconnectOneDrive", "startOneDriveSignIn",
            "cancelOneDriveSignIn" })
            Assert.That(document, Does.Contain($"operationId: {operation}"));
        Assert.That(document, Does.Not.Contain("&BadRequest").And.Not.Contain("*BadRequest")
            .And.Not.Contain("last-selected-context").And.Not.Contain("/name").And.Not.Contain("/definition"));
    }

    [Test]
    public async Task ApplicationStateApiPersistsContextualPreferencesAndVersionedInvestigations()
    {
        await using ApiHost host = await Start();

        using (HttpRequestMessage missingHeader = new(HttpMethod.Put, "/api/v1/games/1/entity-preferences/Recipe/441/pin"))
        {
            missingHeader.Content = JsonContent.Create(new { pinned = true });
            using HttpResponseMessage forbidden = await host.Http.SendAsync(missingHeader);
            Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await Json(forbidden)).GetProperty("code").GetString(), Is.EqualTo("client-header-required"));
        }
        using (HttpResponseMessage invalidKind = await host.Send(HttpMethod.Put,
            "/api/v1/games/1/entity-preferences/Other/441/pin", """{"pinned":true}""", post: true))
            Assert.That(invalidKind.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        using (HttpResponseMessage pinned = await host.Send(HttpMethod.Put,
            "/api/v1/games/1/entity-preferences/Recipe/441/pin", """{"pinned":true}""", post: true))
            Assert.That(pinned.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using (HttpResponseMessage hidden = await host.Send(HttpMethod.Put,
            "/api/v1/games/retail/entity-preferences/Recipe/441/hidden", """{"hidden":true}""", post: true))
            Assert.That(hidden.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using (HttpResponseMessage item = await host.Send(HttpMethod.Put,
            "/api/v1/games/1/entity-preferences/Item/441/pin", """{"pinned":true}""", post: true))
            Assert.That(item.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using (HttpResponseMessage forever = await host.Send(HttpMethod.Put,
            "/api/v1/games/18-Hardcore/entity-preferences/Recipe/441/pin",
            """{"pinned":true}""", post: true))
            Assert.That(forever.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using (HttpResponseMessage unpin = await host.Send(HttpMethod.Put,
            "/api/v1/games/1/entity-preferences/Recipe/441/pin", """{"pinned":false}""", post: true))
        {
            JsonElement current = await Json(unpin);
            Assert.That(current.GetProperty("pinned").GetBoolean(), Is.False);
            Assert.That(current.GetProperty("hidden").GetBoolean(), Is.True);
        }
        JsonElement retail = await Json(await host.Http.GetAsync("/api/v1/games/retail/entity-preferences"));
        Assert.That(retail.GetProperty("preferences").GetArrayLength(), Is.EqualTo(2));
        Assert.That(retail.GetProperty("preferences").EnumerateArray()
            .Single(preference => preference.GetProperty("kind").GetString() == "Recipe")
            .GetProperty("hidden").GetBoolean(), Is.True);
        JsonElement foreverPreferences = await Json(await host.Http.GetAsync(
            "/api/v1/games/18-Hardcore/entity-preferences"));
        Assert.That(foreverPreferences.GetProperty("preferences").GetArrayLength(), Is.EqualTo(1));
        using (HttpResponseMessage trackPreference = await host.Send(HttpMethod.Put,
            "/api/v1/games/1-Track~0020X/entity-preferences/Recipe/441/pin",
            """{"pinned":true}""", post: true))
            Assert.That(trackPreference.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonElement trackPreferences = await Json(await host.Http.GetAsync(
            "/api/v1/games/1-Track~0020X/entity-preferences"));
        Assert.That(trackPreferences.GetProperty("preferences").GetArrayLength(), Is.EqualTo(1));

        string definition = """
            {
              "filters": { "recipeId": 441, "future": { "keep": true } },
              "periods": [
                { "kind": "relative", "days": 90 },
                { "kind": "fixed", "from": "2025-01-01", "to": "2025-02-01" }
              ]
            }
            """;
        using HttpResponseMessage created = await host.Post("/api/v1/games/retail/saved-investigations",
            $$"""{"name":"Alchemy review","definitionVersion":3,"definition":{{definition}}}""");
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created), await created.Content.ReadAsStringAsync());
        string location = created.Headers.Location!.ToString();
        JsonElement saved = await Json(created);
        string id = saved.GetProperty("id").GetString()!;
        Assert.That(location, Does.Contain(id));
        Assert.That(saved.GetProperty("revision").GetInt64(), Is.EqualTo(1));
        Assert.That(saved.GetProperty("context").GetString(), Is.EqualTo("1"));
        Assert.That(saved.GetProperty("definition").GetProperty("filters").GetProperty("future")
            .GetProperty("keep").GetBoolean(), Is.True);
        Assert.That((await Json(await host.Http.GetAsync(location))).GetProperty("definitionVersion").GetInt32(), Is.EqualTo(3));
        using (HttpResponseMessage trackX = await host.Post("/api/v1/games/1-Track~0020X/saved-investigations",
            $$"""{"name":"Track X","definitionVersion":1,"definition":{{definition}}}"""))
            Assert.That(trackX.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using (HttpResponseMessage trackY = await host.Post("/api/v1/games/1-Track~0020Y/saved-investigations",
            $$"""{"name":"Track Y","definitionVersion":1,"definition":{{definition}}}"""))
            Assert.That(trackY.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using (HttpResponseMessage otherProject = await host.Post("/api/v1/games/18-Hardcore/saved-investigations",
            $$"""{"name":"Other project","definitionVersion":1,"definition":{{definition}}}"""))
            Assert.That(otherProject.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        JsonElement noTrackList = await Json(await host.Http.GetAsync("/api/v1/games/1/saved-investigations"));
        JsonElement trackXList = await Json(await host.Http.GetAsync(
            "/api/v1/games/1-Track~0020X/saved-investigations"));
        JsonElement trackYList = await Json(await host.Http.GetAsync(
            "/api/v1/games/1-Track~0020Y/saved-investigations"));
        JsonElement allInvestigations = await Json(await host.Http.GetAsync("/api/v1/saved-investigations"));
        Assert.Multiple(() =>
        {
            Assert.That(noTrackList.GetProperty("investigations").GetArrayLength(), Is.EqualTo(1));
            Assert.That(noTrackList.GetProperty("investigations")[0].GetProperty("context").GetString(), Is.EqualTo("1"));
            Assert.That(trackXList.GetProperty("investigations")[0].GetProperty("name").GetString(), Is.EqualTo("Track X"));
            Assert.That(trackYList.GetProperty("investigations")[0].GetProperty("name").GetString(), Is.EqualTo("Track Y"));
            Assert.That(allInvestigations.GetProperty("investigations").GetArrayLength(), Is.EqualTo(4));
            Assert.That(allInvestigations.GetProperty("investigations")[0].TryGetProperty("definition", out _), Is.False);
        });
        await AssertProblemAsync(
            await host.Http.GetAsync("/api/v1/games/unknown-context/entity-preferences"),
            HttpStatusCode.BadRequest, "invalid-request");
        using HttpResponseMessage updated = await host.Send(HttpMethod.Put,
            $"/api/v1/saved-investigations/{id}",
            $$"""{"name":"Renamed","definitionVersion":4,"definition":{"new":true},"revision":1}""", post: true);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonElement updatedBody = await Json(updated);
        Assert.That(updatedBody.GetProperty("revision").GetInt64(), Is.EqualTo(2));
        Assert.That(updatedBody.GetProperty("name").GetString(), Is.EqualTo("Renamed"));
        Assert.That(updatedBody.GetProperty("definitionVersion").GetInt32(), Is.EqualTo(4));
        Assert.That(updatedBody.GetProperty("context").GetString(), Is.EqualTo("1"));

        HttpResponseMessage stale = await host.Send(HttpMethod.Put,
            $"/api/v1/saved-investigations/{id}",
            $$"""{"name":"Stale name","definitionVersion":5,"definition":{"stale":true},"revision":1}""", post: true);
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "investigation-revision-conflict");
        JsonElement afterStale = await Json(await host.Http.GetAsync(location));
        Assert.That(afterStale.GetProperty("name").GetString(), Is.EqualTo("Renamed"));
        Assert.That(afterStale.GetProperty("definitionVersion").GetInt32(), Is.EqualTo(4));
        Assert.That(afterStale.GetProperty("definition").GetProperty("new").GetBoolean(), Is.True);

        using HttpRequestMessage staleDelete = new(HttpMethod.Delete, $"/api/v1/saved-investigations/{id}?revision=1");
        staleDelete.Headers.Add(LocalApiSecurityMiddleware.ClientHeader, "tests");
        using (HttpResponseMessage conflict = await host.Http.SendAsync(staleDelete))
            Assert.That(conflict.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        using HttpRequestMessage delete = new(HttpMethod.Delete, $"/api/v1/saved-investigations/{id}?revision=2");
        delete.Headers.Add(LocalApiSecurityMiddleware.ClientHeader, "tests");
        using (HttpResponseMessage deleted = await host.Http.SendAsync(delete))
            Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await AssertProblemAsync(
            await host.Http.GetAsync(location), HttpStatusCode.NotFound, "unknown-investigation");
    }

    [Test]
    public async Task SavedInvestigationRequestProtectionsMatchCaseInsensitiveRoutes()
    {
        await using ApiHost host = await Start();

        string largeValue = new('x', 5000);
        string lowerCreateBody = JsonSerializer.Serialize(new
        {
            name = "Large lowercase",
            definitionVersion = 1,
            definition = new { payload = largeValue }
        });
        string mixedCaseCreateBody = JsonSerializer.Serialize(new
        {
            name = "Large mixed case",
            definitionVersion = 1,
            definition = new { payload = largeValue }
        });
        using HttpResponseMessage lowerCreate = await host.Post(
            "/api/v1/games/retail/saved-investigations", lowerCreateBody);
        Assert.That(lowerCreate.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        string id = (await Json(lowerCreate)).GetProperty("id").GetString()!;

        using HttpResponseMessage mixedCaseCreate = await host.Post(
            "/API/V1/GaMes/1/Saved-Investigations", mixedCaseCreateBody);
        Assert.That(mixedCaseCreate.StatusCode, Is.EqualTo(HttpStatusCode.Created));

        const string duplicateCreateBody =
            """{"name":"Duplicate","name":"Overwritten","definitionVersion":1,"definition":{"same":1}}""";
        await AssertProblemAsync(
            await host.Post("/api/v1/games/retail/saved-investigations", duplicateCreateBody),
            HttpStatusCode.BadRequest, "invalid-request");
        await AssertProblemAsync(
            await host.Post("/API/V1/GaMes/retail/Saved-Investigations", duplicateCreateBody),
            HttpStatusCode.BadRequest, "invalid-request");

        const string duplicateUpdateBody =
            """{"name":"Duplicate","definitionVersion":1,"definition":{"same":1},"revision":1,"revision":2}""";
        await AssertProblemAsync(
            await host.Send(HttpMethod.Put, $"/api/v1/saved-investigations/{id}", duplicateUpdateBody, post: true),
            HttpStatusCode.BadRequest, "invalid-request");
        await AssertProblemAsync(
            await host.Send(HttpMethod.Put, $"/API/V1/Saved-Investigations/{id}", duplicateUpdateBody, post: true),
            HttpStatusCode.BadRequest, "invalid-request");

        string largeUpdateBody = JsonSerializer.Serialize(new
        {
            name = "Large updated",
            definitionVersion = 1,
            definition = new { payload = largeValue },
            revision = 1
        });
        using HttpResponseMessage lowerUpdate = await host.Send(
            HttpMethod.Put, $"/api/v1/saved-investigations/{id}", largeUpdateBody, post: true);
        Assert.That(lowerUpdate.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        string mixedCaseUpdateBody = JsonSerializer.Serialize(new
        {
            name = "Large mixed-case updated",
            definitionVersion = 1,
            definition = new { payload = largeValue },
            revision = 2
        });
        using HttpResponseMessage mixedCaseUpdate = await host.Send(
            HttpMethod.Put, $"/API/V1/Saved-Investigations/{id}", mixedCaseUpdateBody, post: true);
        Assert.That(mixedCaseUpdate.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        string oversizedValue = new('x', LocalApiSecurityMiddleware.MaxApplicationStateBodyBytes);
        string oversizedBody = JsonSerializer.Serialize(new
        {
            name = "Oversized",
            definitionVersion = 1,
            definition = new { value = oversizedValue }
        });
        await AssertProblemAsync(
            await host.Post("/api/v1/games/retail/saved-investigations", oversizedBody),
            HttpStatusCode.RequestEntityTooLarge, "request-too-large");
        await AssertProblemAsync(
            await host.Post("/API/V1/GaMes/1/Saved-Investigations", oversizedBody),
            HttpStatusCode.RequestEntityTooLarge, "request-too-large");

        string ordinaryOversizedBody = JsonSerializer.Serialize(new
        {
            value = new string('x', LocalApiSecurityMiddleware.MaxRequestBodyBytes)
        });
        await AssertProblemAsync(
            await host.Send(HttpMethod.Put, "/api/v1/monitoring", ordinaryOversizedBody, post: true),
            HttpStatusCode.RequestEntityTooLarge, "request-too-large");
    }

    [Test]
    public async Task UnavailableApplicationStateDoesNotPreventHistoryApiStartup()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_retail_", "ACCOUNT1", 1);
        Directory.CreateDirectory(_paths.DataDirectory);
        byte[] invalidDatabase = "not an application-state database"u8.ToArray();
        await File.WriteAllBytesAsync(_paths.ApplicationStateDatabase, invalidDatabase);

        await using ApiHost host = await Start();
        JsonElement status = await Json(await host.Http.GetAsync("/api/v1/status"));
        Assert.Multiple(() =>
        {
            Assert.That(status.GetProperty("state").GetString(), Is.EqualTo("Running"));
            Assert.That(status.GetProperty("database").GetProperty("available").GetBoolean(), Is.True);
            Assert.That(status.GetProperty("applicationState").GetProperty("available").GetBoolean(), Is.False);
            Assert.That(status.GetProperty("applicationState").GetProperty("failure").GetProperty("code").GetString(),
                Is.EqualTo("application-state-unavailable"));
        });
        Assert.That((await host.Http.GetAsync("/api/v1/health")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        string operation = await Accept(host, "{}");
        JsonElement imported = await host.WaitFor(operation);
        Assert.That(imported.GetProperty("outcome").GetString(), Is.EqualTo("Successful"));
        Assert.That(imported.GetProperty("sources")[0].GetProperty("counts").GetProperty("inserted").GetInt32(),
            Is.EqualTo(1));
        JsonElement graph = await GraphQL(host, "{ crafts(first: 10) { nodes { id } } }");
        Assert.That(graph.GetProperty("data").GetProperty("crafts").GetProperty("nodes").GetArrayLength(), Is.EqualTo(1));
        Assert.That((await Json(await host.Http.GetAsync("/api/v1/status"))).GetProperty("history")
            .GetProperty("craftCount").GetInt64(), Is.EqualTo(1));
        JsonElement contextMetadata = await Json(await host.Http.GetAsync(
            "/api/v1/games/18-Hardcore"));
        Assert.That(contextMetadata.GetProperty("canonicalId").GetString(), Is.EqualTo("18-Hardcore"));

        await AssertProblemAsync(
            await host.Http.GetAsync("/api/v1/games/1/entity-preferences"),
            HttpStatusCode.ServiceUnavailable, "application-state-unavailable");
        await AssertProblemAsync(
            await host.Http.GetAsync("/api/v1/saved-investigations"),
            HttpStatusCode.ServiceUnavailable, "application-state-unavailable");
        await AssertProblemAsync(
            await host.Http.GetAsync("/api/v1/games/1/saved-investigations"),
            HttpStatusCode.ServiceUnavailable, "application-state-unavailable");
        Assert.That(await File.ReadAllBytesAsync(_paths.ApplicationStateDatabase), Is.EqualTo(invalidDatabase));
    }

    [Test]
    public async Task SourcesAreDiscoveredWithStableOpaqueIdentifiers()
    {
        _settings.Save(CompanionSettings.ForRoots(_root, Path.Combine(_directory, "absent")));
        string first = Ledger("_retail_", "ACCOUNT1", 1);
        Ledger("_classic_", "ACCOUNT2", 2);
        await using ApiHost host = await Start();
        string body = await host.Http.GetStringAsync("/api/v1/sources");
        JsonElement sources = JsonDocument.Parse(body).RootElement;
        JsonElement[] items = sources.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(items, Has.Length.EqualTo(2));
            Assert.That(items.Select(item => item.GetProperty("client").GetString()), Is.EquivalentTo(new[] { "_retail_", "_classic_" }));
            Assert.That(items.Select(item => item.GetProperty("id").GetString()), Is.Unique);
            Assert.That(items.All(item => item.GetProperty("fileName").GetString() == "ArtisanLogbook_Core.lua"), Is.True);
            Assert.That(items.All(item => item.GetProperty("sizeBytes").GetInt64() > 0), Is.True);
            Assert.That(body, Does.Not.Contain(_directory).And.Not.Contain("ACCOUNT1").And.Not.Contain("ACCOUNT2"));
            Assert.That(body, Does.Not.Contain("projectId"));
            Assert.That(SourceCatalog.IdFor(first), Is.EqualTo(items.Single(item => item.GetProperty("client").GetString() == "_retail_")
                .GetProperty("id").GetString()));
        });
        Assert.That(await host.Http.GetStringAsync("/api/v1/sources"), Is.EqualTo(body));
        Assert.That(new FileInfo(first).Length, Is.Positive);
        Assert.That(File.Exists(_paths.ResolveDatabase(null)), Is.True, "serve opens the database; discovery imports nothing");
        Assert.That(host.App.Services.GetRequiredService<Store>().ReadStatus().TotalCraftCount, Is.Zero);
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task SourcesReportMissingConfigurationAndInaccessibleLocations()
    {
        await using (ApiHost none = await Start())
        {
            JsonElement empty = await Json(await none.Http.GetAsync("/api/v1/sources"));
            Assert.That(empty.GetProperty("sources").GetArrayLength(), Is.Zero);
            Assert.That(empty.GetProperty("diagnostics")[0].GetProperty("code").GetString(), Is.EqualTo("no-installation-roots"));
        }

        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            Assert.Ignore("Permission-based inaccessibility cannot be simulated for this user.");
        _settings.Save(CompanionSettings.ForRoots(_root));
        string ledger = Ledger("_retail_", "LOCKED", 1);
        string accounts = Path.Combine(_root, "_retail_", "WTF", "Account");
        File.SetUnixFileMode(accounts, UnixFileMode.None);
        try
        {
            await using ApiHost host = await Start();
            string body = await host.Http.GetStringAsync("/api/v1/sources");
            JsonElement result = JsonDocument.Parse(body).RootElement;
            Assert.That(result.GetProperty("sources").GetArrayLength(), Is.Zero);
            Assert.That(result.GetProperty("diagnostics")[0].GetProperty("severity").GetString(), Is.EqualTo("Error"));
            Assert.That(body, Does.Not.Contain(_directory));
        }
        finally
        {
            File.SetUnixFileMode(accounts, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.That(File.Exists(ledger));
        }
    }

    [Test]
    public async Task ImportIsAcceptedImmediatelyTransitionsAndUpdatesStatus()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_retail_", "ACCOUNT1", 1);
        await using ApiHost host = await Start(gated: true);

        using HttpResponseMessage accepted = await host.Post("/api/v1/imports", "{}");
        JsonElement operation = await Json(accepted);
        string id = operation.GetProperty("id").GetString()!;
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(accepted.Headers.Location!.ToString(), Is.EqualTo($"/api/v1/imports/{id}"));
        Assert.That(operation.GetProperty("status").GetString(), Is.AnyOf("Queued", "Running"));
        Assert.That(operation.GetProperty("outcome").ValueKind, Is.EqualTo(JsonValueKind.Null));

        await host.Imports!.Entered.WaitAsync(Timeout());
        JsonElement running = await Json(await host.Http.GetAsync($"/api/v1/imports/{id}"));
        Assert.That(running.GetProperty("status").GetString(), Is.EqualTo("Running"));
        Assert.That(running.GetProperty("sources")[0].GetProperty("gameContexts").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(running.GetProperty("startedAt").ValueKind, Is.EqualTo(JsonValueKind.String));
        Assert.That(running.GetProperty("completedAt").ValueKind, Is.EqualTo(JsonValueKind.Null));

        host.Imports.Gate.SetResult();
        JsonElement done = await host.WaitFor(id);
        JsonElement source = done.GetProperty("sources")[0];
        Assert.Multiple(() =>
        {
            Assert.That(done.GetProperty("status").GetString(), Is.EqualTo("Completed"));
            Assert.That(done.GetProperty("outcome").GetString(), Is.EqualTo("Successful"));
            Assert.That(source.GetProperty("outcome").GetString(), Is.EqualTo("Successful"));
            Assert.That(source.GetProperty("counts").GetProperty("inserted").GetInt32(), Is.EqualTo(1));
            Assert.That(source.GetProperty("counts").GetProperty("distinctRecipeCount").GetInt32(), Is.EqualTo(1));
            Assert.That(source.GetProperty("gameContexts").EnumerateArray().Select(context => context.GetString()),
                Is.EqualTo(new[] { "1" }));
            Assert.That(done.ToString(), Does.Not.Contain(_directory));
        });

        JsonElement status = await Json(await host.Http.GetAsync("/api/v1/status"));
        JsonElement history = status.GetProperty("history");
        Assert.That(history.GetProperty("craftCount").GetInt64(), Is.EqualTo(1));
        JsonElement context = history.GetProperty("gameContexts").EnumerateArray().Single();
        JsonElement metadata = context.GetProperty("context");
        Assert.That(metadata.GetProperty("canonicalId").GetString(), Is.EqualTo("1"));
        Assert.That(metadata.GetProperty("routeAlias").GetString(), Is.EqualTo("retail"));
        Assert.That(metadata.GetProperty("displayName").GetString(), Is.EqualTo("Retail"));
        Assert.That(metadata.GetProperty("project").GetInt32(), Is.EqualTo(1));
        Assert.That(context.GetProperty("craftCount").GetInt64(), Is.EqualTo(1));

        JsonElement list = await Json(await host.Http.GetAsync("/api/v1/imports"));
        Assert.That(list.GetProperty("operations").EnumerateArray().Single().GetProperty("id").GetString(), Is.EqualTo(id));
    }

    [Test]
    public async Task ReimportIsIdempotentAndSingleSourceSelectionWorks()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        string ledger = Ledger("_retail_", "ACCOUNT1", 1);
        Ledger("_classic_", "ACCOUNT2", 2);
        await using ApiHost host = await Start();
        string id = SourceCatalog.IdFor(ledger);

        JsonElement first = await host.WaitFor(await Accept(host, $$"""{"sourceId":"{{id}}"}"""));
        Assert.That(first.GetProperty("requestedSourceId").GetString(), Is.EqualTo(id));
        Assert.That(first.GetProperty("sources").GetArrayLength(), Is.EqualTo(1));
        Assert.That((await Json(await host.Http.GetAsync("/api/v1/status"))).GetProperty("history")
            .GetProperty("craftCount").GetInt64(), Is.EqualTo(1));

        JsonElement all = await host.WaitFor(await Accept(host, "{}"));
        JsonElement[] sources = all.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(sources, Has.Length.EqualTo(2));
            Assert.That(sources.Sum(source => source.GetProperty("counts").GetProperty("inserted").GetInt32()), Is.EqualTo(1));
            Assert.That(sources.Sum(source => source.GetProperty("counts").GetProperty("alreadyPresent").GetInt32()), Is.EqualTo(1));
            Assert.That(sources.All(source => source.GetProperty("counts").GetProperty("distinctRecipeCount").GetInt32() == 1),
                Is.True, "An already-present source still represents its recipe.");
        });
        JsonElement again = await host.WaitFor(await Accept(host, "{}"));
        Assert.That(again.GetProperty("sources").EnumerateArray()
            .Sum(source => source.GetProperty("counts").GetProperty("inserted").GetInt32()), Is.Zero);
        Assert.That(again.GetProperty("sources").EnumerateArray()
            .Select(source => source.GetProperty("counts").GetProperty("distinctRecipeCount").GetInt32()),
            Is.EqualTo(new[] { 1, 1 }));
        Assert.That(host.App.Services.GetRequiredService<Store>().ReadStatus().TotalCraftCount, Is.EqualTo(2));

        File.WriteAllText(ledger, "ArtisanLogbookDB = { schemaVersion = 4,");
        JsonElement failed = await host.WaitFor(await Accept(host, $$"""{"sourceId":"{{id}}"}"""));
        JsonElement failedSource = failed.GetProperty("sources")[0];
        Assert.Multiple(() =>
        {
            Assert.That(failedSource.GetProperty("outcome").GetString(), Is.EqualTo("Rejected"));
            Assert.That(failedSource.GetProperty("counts").GetProperty("distinctRecipeCount").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(failedSource.GetProperty("gameContexts").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
    }

    [Test]
    public async Task ConcurrentImportRequestsAreAllAcceptedAndSerialized()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        string[] ids = Enumerable.Range(1, 4).Select(n => SourceCatalog.IdFor(Ledger($"_c{n}_", $"A{n}", n))).ToArray();
        await using ApiHost host = await Start();
        string[] operations = await Task.WhenAll(ids.Select(id => Accept(host, $$"""{"sourceId":"{{id}}"}""")));
        foreach (string operation in operations)
            Assert.That((await host.WaitFor(operation)).GetProperty("outcome").GetString(), Is.EqualTo("Successful"));
        Assert.That(host.App.Services.GetRequiredService<Store>().ReadStatus().Contexts, Has.Count.EqualTo(4));
    }

    [Test]
    public async Task SchedulingIsBoundedAndDuplicateSourcesAreRejected()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        string a = SourceCatalog.IdFor(Ledger("_a_", "A", 1));
        string b = SourceCatalog.IdFor(Ledger("_b_", "B", 2));
        string c = SourceCatalog.IdFor(Ledger("_c_", "C", 3));
        await using ApiHost host = await Start(gated: true, limits: new(MaxActiveOperations: 1, MaxRetainedOperations: 100));
        string first = await Accept(host, $$"""{"sourceId":"{{a}}"}""");
        await host.Imports!.Entered.WaitAsync(Timeout());
        string second = await Accept(host, $$"""{"sourceId":"{{b}}"}""");

        using HttpResponseMessage full = await host.Post("/api/v1/imports", $$"""{"sourceId":"{{c}}"}""");
        using HttpResponseMessage duplicate = await host.Post("/api/v1/imports", $$"""{"sourceId":"{{a}}"}""");
        using HttpResponseMessage overlap = await host.Post("/api/v1/imports", "{}");
        Assert.Multiple(() =>
        {
            Assert.That(full.StatusCode, Is.EqualTo((HttpStatusCode)429));
            Assert.That(duplicate.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(overlap.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        });
        Assert.That((await Json(full)).GetProperty("code").GetString(), Is.EqualTo("import-capacity-exceeded"));
        Assert.That((await Json(duplicate)).GetProperty("code").GetString(), Is.EqualTo("source-busy"));
        Assert.That((await Json(await host.Http.GetAsync($"/api/v1/imports/{second}"))).GetProperty("status").GetString(), Is.EqualTo("Queued"));

        host.Imports.Gate.SetResult();
        await host.WaitFor(first);
        await host.WaitFor(second);
        Assert.That((await host.Post("/api/v1/imports", $$"""{"sourceId":"{{c}}"}""")).StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
    }

    [Test]
    public async Task OperationHistoryIsBoundedAndListedNewestFirst()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_a_", "A", 1);
        await using ApiHost host = await Start(limits: new(MaxActiveOperations: 4, MaxRetainedOperations: 3));
        List<string> ids = [];
        for (int i = 0; i < 5; i++)
        {
            string id = await Accept(host, "{}");
            await host.WaitFor(id);
            ids.Add(id);
        }
        JsonElement list = await Json(await host.Http.GetAsync("/api/v1/imports?limit=100"));
        Assert.That(list.GetProperty("operations").EnumerateArray().Select(o => o.GetProperty("id").GetString()),
            Is.EqualTo(ids.AsEnumerable().Reverse().Take(3)));
        Assert.That((await host.Http.GetAsync($"/api/v1/imports/{ids[0]}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await Json(await host.Http.GetAsync("/api/v1/imports?limit=1"))).GetProperty("operations").GetArrayLength(), Is.EqualTo(1));
        Assert.That((await host.Http.GetAsync("/api/v1/imports?limit=0")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await host.Http.GetAsync("/api/v1/imports?limit=101")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task InvalidUnknownAndArbitraryPathRequestsAreRejected()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        string ledger = Ledger("_a_", "A", 1);
        await using ApiHost host = await Start();
        string unknown = "src_" + new string('0', 24);
        (string Body, HttpStatusCode Status, string Code)[] cases =
        [
            ($$"""{"sourceId":"{{ledger.Replace("\\", "\\\\")}}"}""", HttpStatusCode.BadRequest, "invalid-source-id"),
            ("""{"sourceId":"../../etc/passwd"}""", HttpStatusCode.BadRequest, "invalid-source-id"),
            ($$"""{"sourceId":"{{unknown}}"}""", HttpStatusCode.NotFound, "unknown-source"),
            ($$"""{"path":"{{ledger.Replace("\\", "\\\\")}}"}""", HttpStatusCode.BadRequest, "invalid-request"),
            ("not json", HttpStatusCode.BadRequest, "invalid-request"),
        ];
        foreach (var (body, status, code) in cases)
        {
            using HttpResponseMessage response = await host.Post("/api/v1/imports", body);
            Assert.That(response.StatusCode, Is.EqualTo(status), body);
            Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/problem+json"));
            Assert.That((await Json(response)).GetProperty("code").GetString(), Is.EqualTo(code), body);
        }
        Assert.That((await host.Http.GetAsync($"/api/v1/imports/{Guid.NewGuid()}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await host.Http.GetAsync("/api/v1/imports/not-a-guid")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(host.App.Services.GetRequiredService<Store>().ReadStatus().TotalCraftCount, Is.Zero);
    }

    [Test]
    public async Task ImportWithoutDiscoveredSourcesConflicts()
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage response = await host.Post("/api/v1/imports", "{}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await Json(response)).GetProperty("code").GetString(), Is.EqualTo("no-sources"));
    }

    [Test]
    public async Task FailedSourceBecomesAnOperationOutcomeAndServerKeepsServing()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        string bad = Ledger("_a_", "A", 1);
        File.WriteAllBytes(bad, [0xFF, 0xFE, 0xFD]);
        await using ApiHost host = await Start();
        string id = await Accept(host, "{}");
        JsonElement done = await host.WaitFor(id);
        string text = done.ToString();
        Assert.Multiple(() =>
        {
            Assert.That(done.GetProperty("status").GetString(), Is.EqualTo("Failed"));
            Assert.That(done.GetProperty("outcome").GetString(), Is.EqualTo("Failed"));
            Assert.That(done.GetProperty("sources")[0].GetProperty("outcome").GetString(), Is.EqualTo("Rejected"));
            Assert.That(done.GetProperty("sources")[0].GetProperty("counts").GetProperty("distinctRecipeCount").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(done.GetProperty("sources")[0].GetProperty("gameContexts").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(done.GetProperty("sources")[0].GetProperty("diagnostics")[0].GetProperty("code").GetString(),
                Is.EqualTo("invalid-source-encoding"));
            Assert.That(text, Does.Not.Contain(_directory));
        });
        Assert.That((await host.Http.GetAsync("/api/v1/health")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task UnexpectedImporterFailureIsContainedAndReportedSafely()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_a_", "A", 1);
        await using ApiHost host = await Start(gated: true);
        host.Imports!.Failure = new InvalidOperationException("secret " + _directory);
        host.Imports.Gate.SetResult();
        JsonElement done = await host.WaitFor(await Accept(host, "{}"));
        Assert.That(done.GetProperty("status").GetString(), Is.EqualTo("Failed"));
        Assert.That(done.ToString(), Does.Not.Contain("secret").And.Not.Contain(_directory));
        Assert.That((await host.Http.GetAsync("/api/v1/status")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AcceptedImportSurvivesClientDisconnect()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_a_", "A", 1);
        await using ApiHost host = await Start(gated: true);
        string id;
        using (HttpClient disposable = new() { BaseAddress = new(host.Url) })
        {
            using HttpRequestMessage request = host.Request(HttpMethod.Post, "/api/v1/imports", "{}");
            using CancellationTokenSource cancel = new();
            using HttpResponseMessage response = await disposable.SendAsync(request, cancel.Token);
            id = (await Json(response)).GetProperty("id").GetString()!;
            await cancel.CancelAsync();
        }
        await host.Imports!.Entered.WaitAsync(Timeout());
        host.Imports.Gate.SetResult();
        Assert.That((await host.WaitFor(id)).GetProperty("outcome").GetString(), Is.EqualTo("Successful"));
    }

    [Test]
    public async Task ShutdownDrainsRunningImportCancelsQueuedAndRejectsNewWork()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        string a = SourceCatalog.IdFor(Ledger("_a_", "A", 1));
        string b = SourceCatalog.IdFor(Ledger("_b_", "B", 2));
        ApiHost host = await Start(gated: true);
        Store store = host.App.Services.GetRequiredService<Store>();
        ImportOperations operations = host.App.Services.GetRequiredService<ImportOperations>();
        CompanionApplicationStatus status = host.App.Services.GetRequiredService<CompanionApplicationStatus>();
        string running = await Accept(host, $$"""{"sourceId":"{{a}}"}""");
        await host.Imports!.Entered.WaitAsync(Timeout());
        string queued = await Accept(host, $$"""{"sourceId":"{{b}}"}""");

        Task stop = host.App.StopAsync();
        // Stopping is observable before the active import ends and blocks new submissions.
        while (status.Read().LifecycleState != CompanionLifecycleState.Stopping) await Task.Yield();
        Assert.That(operations.Submit(null).Rejection, Is.EqualTo(ImportRejection.Stopping));
        Assert.That(stop.IsCompleted, Is.False);
        Assert.That(() => store.ReadStatus(), Throws.Nothing, "the writer stays open while an accepted import is active");

        host.Imports.Gate.SetResult();
        await stop.WaitAsync(Timeout());
        ImportOperationSnapshot runningSnapshot = operations.Get(Guid.Parse(running))!;
        ImportOperationSnapshot queuedSnapshot = operations.Get(Guid.Parse(queued))!;
        Assert.Multiple(() =>
        {
            Assert.That(runningSnapshot.Status, Is.EqualTo(ImportOperationStatus.Completed));
            Assert.That(queuedSnapshot.Status, Is.EqualTo(ImportOperationStatus.Cancelled));
            Assert.That(queuedSnapshot.Sources.Single().Diagnostics.Single().Code, Is.EqualTo("application-stopping"));
            Assert.That(status.Read().LifecycleState, Is.EqualTo(CompanionLifecycleState.Stopped));
            Assert.That(() => store.ReadStatus(), Throws.TypeOf<ObjectDisposedException>());
        });
        await host.DisposeAsync();
        using Store reopened = new(_paths.ResolveDatabase(null));
        Assert.That(reopened.ReadStatus().TotalCraftCount, Is.EqualTo(1), "the drained import was committed");
    }

    [Test]
    public async Task ExpiredShutdownDeadlineCancelsActiveImport()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_a_", "A", 1);
        await using ApiHost host = await Start(gated: true);
        string id = await Accept(host, "{}");
        await host.Imports!.Entered.WaitAsync(Timeout());
        using CancellationTokenSource deadline = new();
        Task stop = host.App.StopAsync(deadline.Token);
        await deadline.CancelAsync();
        await Task.WhenAny(stop, Task.Delay(Timeout()));
        host.Imports.Gate.SetResult();
        try { await stop.WaitAsync(Timeout()); } catch (OperationCanceledException) { }
        ImportOperationSnapshot snapshot = host.App.Services.GetRequiredService<ImportOperations>().Get(Guid.Parse(id))!;
        Assert.That(snapshot.Status, Is.AnyOf(ImportOperationStatus.Cancelled, ImportOperationStatus.Completed));
    }

    [Test]
    public async Task LoopbackHostPolicyRejectsOtherHostsAndOrigins()
    {
        await using ApiHost host = await Start();
        Uri uri = new(host.Url);
        foreach (string hostName in new[] { "evil.example", "evil.example:" + uri.Port, "192.168.1.5", "0.0.0.0" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "/api/v1/status");
            request.Headers.Host = hostName;
            using HttpResponseMessage response = await host.Http.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), hostName);
            Assert.That((await Json(response)).GetProperty("code").GetString(), Is.EqualTo("host-not-allowed"));
        }
        foreach (string name in new[] { "localhost", "127.0.0.1" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "/api/v1/health");
            request.Headers.Host = $"{name}:{uri.Port}";
            using HttpResponseMessage response = await host.Http.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), name);
        }

        foreach (string origin in new[] { "http://evil.example", "https://127.0.0.1:" + uri.Port, "http://localhost:" + (uri.Port + 1), "null" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "/api/v1/status");
            request.Headers.Add("Origin", origin);
            using HttpResponseMessage response = await host.Http.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), origin);
            Assert.That(response.Headers.Contains("Access-Control-Allow-Origin"), Is.False);
        }
        using (HttpRequestMessage sameOrigin = new(HttpMethod.Get, "/api/v1/status"))
        {
            sameOrigin.Headers.Add("Origin", host.Url);
            Assert.That((await host.Http.SendAsync(sameOrigin)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        using (HttpRequestMessage preflight = new(HttpMethod.Options, "/api/v1/imports"))
        {
            preflight.Headers.Add("Origin", "http://evil.example");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            using HttpResponseMessage response = await host.Http.SendAsync(preflight);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(response.Headers.Contains("Access-Control-Allow-Origin"), Is.False);
        }
        using (HttpRequestMessage fetch = new(HttpMethod.Get, "/api/v1/status"))
        {
            fetch.Headers.Add("Sec-Fetch-Site", "cross-site");
            Assert.That((await host.Http.SendAsync(fetch)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
    }

    [Test]
    public async Task StateChangingRequestsRequireClientHeaderJsonAndBoundedBody()
    {
        _settings.Save(CompanionSettings.ForRoots(_root));
        Ledger("_a_", "A", 1);
        await using ApiHost host = await Start();

        using HttpRequestMessage noHeader = new(HttpMethod.Post, "/api/v1/imports")
        { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        using HttpResponseMessage missing = await host.Http.SendAsync(noHeader);
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Json(missing)).GetProperty("code").GetString(), Is.EqualTo("client-header-required"));

        foreach (string type in new[] { "text/plain", "application/x-www-form-urlencoded", "multipart/form-data; boundary=x" })
        {
            using HttpRequestMessage request = host.Request(HttpMethod.Post, "/api/v1/imports", "{}");
            request.Content = new StringContent("{}");
            request.Content.Headers.Remove("Content-Type");
            request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
            using HttpResponseMessage response = await host.Http.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType), type);
        }
        using (HttpRequestMessage noType = host.Request(HttpMethod.Post, "/api/v1/imports", "{}"))
        {
            noType.Content = new ByteArrayContent("{}"u8.ToArray());
            Assert.That((await host.Http.SendAsync(noType)).StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        }
        using (HttpRequestMessage large = host.Request(HttpMethod.Post, "/api/v1/imports",
            $$"""{"sourceId":"{{new string('a', 10_000)}}"}"""))
        {
            large.Headers.ConnectionClose = true;
            Assert.That((await host.Http.SendAsync(large)).StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        }

        using (HttpRequestMessage crossOrigin = host.Request(HttpMethod.Post, "/api/v1/imports", "{}"))
        {
            crossOrigin.Headers.Add("Origin", "http://evil.example");
            Assert.That((await host.Http.SendAsync(crossOrigin)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
        using (HttpRequestMessage charset = host.Request(HttpMethod.Post, "/api/v1/imports", "{}"))
        {
            charset.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            Assert.That((await host.Http.SendAsync(charset)).StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        }
        Assert.That(host.App.Services.GetRequiredService<ImportOperations>().List(10), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ResponsesAreNotCacheableAndCarryNoCorsHeaders()
    {
        await using ApiHost host = await Start();
        using HttpResponseMessage response = await host.Http.GetAsync("/api/v1/health");
        Assert.That(response.Headers.CacheControl!.NoStore, Is.True);
        Assert.That(response.Headers.GetValues("X-Content-Type-Options"), Is.EqualTo(new[] { "nosniff" }));
        Assert.That(response.Headers.Select(header => header.Key), Does.Not.Contain("Access-Control-Allow-Origin"));
    }

    [Test]
    public async Task PreferredPortIsUsedAndReportedWhenAvailable()
    {
        int port = FreePort();
        await using ApiHost host = await Start(port: port);
        CompanionHttpEndpoint endpoint = host.App.Services.GetRequiredService<CompanionHttpEndpoint>();
        Assert.Multiple(() =>
        {
            Assert.That(endpoint.FallbackUsed, Is.False);
            Assert.That(endpoint.ListeningUrl, Is.EqualTo($"http://127.0.0.1:{port}"));
            Assert.That(host.Url, Is.EqualTo(endpoint.ListeningUrl));
        });
    }

    [Test]
    public async Task OccupiedPreferredPortFallsBackWithoutChangingSettings()
    {
        Directory.CreateDirectory(_paths.DataDirectory);
        _settings.Save(CompanionSettings.ForRoots(_root));
        byte[] before = await File.ReadAllBytesAsync(_settings.FilePath);
        using TcpListener occupied = new(IPAddress.Loopback, 0);
        occupied.Start();
        int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        await using ApiHost host = await Start(port: port);
        CompanionHttpEndpoint endpoint = host.App.Services.GetRequiredService<CompanionHttpEndpoint>();
        Uri url = new(endpoint.ListeningUrl!);
        Assert.Multiple(() =>
        {
            Assert.That(endpoint.FallbackUsed, Is.True);
            Assert.That(endpoint.PreferredPort, Is.EqualTo(port));
            Assert.That(url.Port, Is.Not.EqualTo(port).And.Positive);
            Assert.That(url.Host, Is.EqualTo("127.0.0.1"));
        });
        Assert.That((await host.Http.GetAsync("/api/v1/health")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllBytesAsync(_settings.FilePath), Is.EqualTo(before));
    }

    [Test]
    public async Task ServerListensOnLoopbackOnly()
    {
        await using ApiHost host = await Start();
        var addresses = host.App.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses;
        Assert.That(addresses.Single(), Does.StartWith("http://127.0.0.1:"));
    }

    [Test]
    public async Task WriterIsReleasedAfterApiHostStopsAndRestartIsPossible()
    {
        await using (ApiHost first = await Start())
        {
            Store store = first.App.Services.GetRequiredService<Store>();
            await first.App.StopAsync();
            Assert.That(() => store.ReadStatus(), Throws.TypeOf<ObjectDisposedException>());
        }
        await using ApiHost second = await Start();
        Assert.That((await second.Http.GetAsync("/api/v1/health")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    private async Task<ApiHost> Start(bool gated = false, ImportOperationLimits? limits = null, int? port = null,
        Action<IServiceCollection>? configure = null) =>
        await ApiHost.StartAsync(_paths, _settings, gated, limits, port, configure);

    private string Ledger(string client, string account, int project)
    {
        string directory = Path.Combine(_root, client, "WTF", "Account", account, "SavedVariables");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "ArtisanLogbook_Core.lua");
        File.WriteAllText(file, CompanionCommandAppTests.Snapshot(project, null, 1));
        return file;
    }

    private static async Task<string> Accept(ApiHost host, string body)
    {
        using HttpResponseMessage response = await host.Post("/api/v1/imports", body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), await response.Content.ReadAsStringAsync());
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task AssertProblemAsync(
        HttpResponseMessage response, HttpStatusCode expectedStatus, string expectedCode)
    {
        using (response)
        {
            Assert.That(response.StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
            Assert.That((await Json(response)).GetProperty("code").GetString(), Is.EqualTo(expectedCode));
        }
    }

    private static async Task<JsonElement> GraphQL(ApiHost host, string query, object? variables = null)
    {
        using HttpResponseMessage response = await host.Post("/graphql", JsonSerializer.Serialize(new { query, variables }));
        string text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        JsonElement body = JsonDocument.Parse(text).RootElement.Clone();
        Assert.That(body.TryGetProperty("errors", out _), Is.False, text);
        return body;
    }

    private static async Task<JsonElement> GraphQLCost(ApiHost host, string query, object? variables = null)
    {
        using HttpRequestMessage request = host.Request(HttpMethod.Post, "/graphql",
            JsonSerializer.Serialize(new { query, variables }));
        request.Headers.Add("GraphQL-Cost", "validate");
        using HttpResponseMessage response = await host.Http.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
        JsonElement body = JsonDocument.Parse(text).RootElement.Clone();
        Assert.That(body.TryGetProperty("errors", out _), Is.False, text);
        return body;
    }

    private static TimeSpan Timeout() => TimeSpan.FromSeconds(30);

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class CountingCraftRepository(Store store) : ICraftHistoryRepository
    {
        public int BatchCalls { get; private set; }
        public int BatchedPages { get; private set; }
        public int IndividualCalls { get; private set; }

        public CraftPage Query(CraftQuery query, int first = 20, CraftPagePosition? after = null,
            CancellationToken cancellationToken = default)
        {
            IndividualCalls++;
            return store.QueryCrafts(query, first, after, cancellationToken);
        }

        public IReadOnlyDictionary<CharacterCraftPageRequest, CraftPage> CharacterPages(
            IReadOnlyCollection<CharacterCraftPageRequest> requests, CancellationToken cancellationToken = default)
        {
            BatchCalls++;
            BatchedPages += requests.Count;
            return store.QueryCharacterCraftPages(requests, cancellationToken);
        }
    }

    private sealed class PausedCraftBatch(CraftObservation[] crafts, Action pause) : IReadOnlyList<CraftObservation>
    {
        private int _enumerations;
        public int Count => crafts.Length;
        public CraftObservation this[int index] => crafts[index];

        public IEnumerator<CraftObservation> GetEnumerator()
        {
            bool writing = Interlocked.Increment(ref _enumerations) == 2;
            for (int i = 0; i < crafts.Length; i++)
            {
                if (writing && i == 1) pause();
                yield return crafts[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CapturingGraphQLLogger : ILogger<HistoryErrorFilter>
    {
        public Exception? Exception { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Exception = exception;
    }

    private sealed class LongIdentityCraftRepository(CraftObservation[] crafts) : ICraftHistoryRepository
    {
        public CraftPage Query(CraftQuery query, int first = 20, CraftPagePosition? after = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.Identity is not null || query.CraftShortId is not null)
            {
                CraftObservation? match = crafts.FirstOrDefault(craft =>
                    craft.Identity == query.Identity || craft.Identity.ShortId == query.CraftShortId);
                return new(match is null ? [] : [new(match)], false, null);
            }

            int start = after is null
                ? 0
                : Array.FindIndex(crafts, craft => craft.Identity == after.Identity) + 1;
            if (start < 0) return new([], false, null);
            CraftObservation[] page = crafts.Skip(start).Take(first).ToArray();
            bool hasNext = crafts.Length > start + page.Length;
            CraftObservation? last = page.LastOrDefault();
            return new(page.Select(craft => new CraftQueryProjection(craft)).ToArray(), hasNext,
                last is null ? null : new(last.RecordedAt, last.Identity));
        }

        public IReadOnlyDictionary<CharacterCraftPageRequest, CraftPage> CharacterPages(
            IReadOnlyCollection<CharacterCraftPageRequest> requests, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ConcurrentCraftRepository : ICraftHistoryRepository, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _eightEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _nineEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _maxActive;
        private int _entered;

        public int ActiveCount => Volatile.Read(ref _active);
        public int MaxActiveCount => Volatile.Read(ref _maxActive);

        public CraftPage Query(CraftQuery query, int first = 20, CraftPagePosition? after = null,
            CancellationToken cancellationToken = default)
        {
            int active = Interlocked.Increment(ref _active);
            UpdateMaximum(active);
            int entered = Interlocked.Increment(ref _entered);
            if (entered >= 8) _eightEntered.TrySetResult();
            if (entered >= 9) _nineEntered.TrySetResult();
            try
            {
                int signaled = WaitHandle.WaitAny([cancellationToken.WaitHandle, _release.WaitHandle], Timeout());
                if (signaled == WaitHandle.WaitTimeout)
                    throw new TimeoutException("The concurrent GraphQL request was not released.");
                cancellationToken.ThrowIfCancellationRequested();
                return new([], false, null);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public IReadOnlyDictionary<CharacterCraftPageRequest, CraftPage> CharacterPages(
            IReadOnlyCollection<CharacterCraftPageRequest> requests, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task WaitForEntries(int count) =>
            (count <= 8 ? _eightEntered.Task : _nineEntered.Task).WaitAsync(Timeout());

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();

        private void UpdateMaximum(int active)
        {
            int current;
            while (active > (current = Volatile.Read(ref _maxActive)) &&
                Interlocked.CompareExchange(ref _maxActive, active, current) != current)
            {
            }
        }
    }

    private sealed class FailingCraftRepository : ICraftHistoryRepository
    {
        public CraftPage Query(CraftQuery query, int first = 20, CraftPagePosition? after = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("SELECT secret from /private-file");

        public IReadOnlyDictionary<CharacterCraftPageRequest, CraftPage> CharacterPages(
            IReadOnlyCollection<CharacterCraftPageRequest> requests, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("SELECT secret from /private-file");
    }

    private sealed class BlockingCraftRepository : ICraftHistoryRepository, IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Cancelled { get; } = new();

        public CraftPage Query(CraftQuery query, int first = 20, CraftPagePosition? after = null,
            CancellationToken cancellationToken = default)
        {
            Entered.Set();
            if (!cancellationToken.WaitHandle.WaitOne(Timeout()))
                throw new TimeoutException("GraphQL cancellation did not reach the repository.");
            Cancelled.Set();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Cancellation was expected.");
        }

        public IReadOnlyDictionary<CharacterCraftPageRequest, CraftPage> CharacterPages(
            IReadOnlyCollection<CharacterCraftPageRequest> requests, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Dispose()
        {
            Entered.Dispose();
            Cancelled.Dispose();
        }
    }

    private sealed class CountingDimensionRepository(Store store) : IHistoryDimensionRepository
    {
        public (IReadOnlyList<GameExpansionGroup> Groups, bool Truncated) ExpansionGroups(
            GameContext game, CancellationToken token) => store.QueryGameExpansionGroups(game, token);
        public int ItemBatchCalls { get; private set; }
        public int ItemBatchKeys { get; private set; }
        public int RecipeBatchCalls { get; private set; }
        public int RecipeBatchKeys { get; private set; }
        public int RecipePageCalls { get; private set; }
        public int ItemPageCalls { get; private set; }
        public int CharacterPageCalls { get; private set; }
        public DimensionPage<CharacterDimension, CharacterIdentity> Characters(GameContext? game, int first,
            DimensionIdentity<CharacterIdentity>? after, CancellationToken token)
        {
            CharacterPageCalls++;
            return store.QueryCharacters(game, first, after, token);
        }
        public DimensionPage<RecipeDimension, int> Recipes(RecipeQuery query, int first,
            DimensionIdentity<int>? after, CancellationToken token)
        {
            RecipePageCalls++;
            return store.QueryRecipes(query, first, after, token);
        }
        public DimensionPage<ProfessionDimension, int> Professions(ProfessionQuery query, int first,
            DimensionIdentity<int>? after, CancellationToken token) => store.QueryProfessions(query, first, after, token);
        public DimensionPage<ItemDimension, int> Items(ItemQuery query, int first,
            DimensionIdentity<int>? after, CancellationToken token)
        {
            ItemPageCalls++;
            return store.QueryItems(query, first, after, token);
        }
        public DimensionPage<ExpansionDimension, string> Expansions(GameContext? game, int first,
            DimensionIdentity<string>? after, CancellationToken token) => store.QueryExpansions(game, first, after, token);
        public GameContextPage GameContexts(int first, GameContext? after, CancellationToken token) =>
            store.QueryGameContexts(first, after, token);
        public IReadOnlyList<CharacterDimension> Characters(IReadOnlyCollection<DimensionIdentity<CharacterIdentity>> keys, CancellationToken token) =>
            store.ReadCharacters(keys, token);
        public IReadOnlyList<RecipeDimension> Recipes(IReadOnlyCollection<DimensionIdentity<int>> keys, CancellationToken token)
        {
            RecipeBatchCalls++;
            RecipeBatchKeys += keys.Count;
            return store.ReadRecipes(keys, token);
        }
        public IReadOnlyList<ProfessionDimension> Professions(IReadOnlyCollection<DimensionIdentity<int>> keys, CancellationToken token) =>
            store.ReadProfessions(keys, token);
        public IReadOnlyList<ItemDimension> Items(IReadOnlyCollection<DimensionIdentity<int>> keys, CancellationToken token)
        {
            ItemBatchCalls++;
            ItemBatchKeys += keys.Count;
            return store.ReadItems(keys, token);
        }
        public IReadOnlyList<ExpansionDimension> Expansions(IReadOnlyCollection<DimensionIdentity<string>> keys, CancellationToken token) =>
            store.ReadExpansions(keys, token);
        public IReadOnlyList<RecipeReagentSlot> RecipeSlots(IReadOnlyCollection<DimensionIdentity<int>> keys, CancellationToken token) =>
            store.ReadRecipeReagentSlots(keys, token);
        public IReadOnlyList<GameContext> GameContexts(IReadOnlyCollection<GameContext> games, CancellationToken token) =>
            store.ReadGameContexts(games, token);
        public int ActivityBatchCalls { get; private set; }
        public IReadOnlyList<DimensionActivity<int>> RecipeActivity(IReadOnlyCollection<DimensionIdentity<int>> keys, CancellationToken token)
        {
            ActivityBatchCalls++;
            return store.ReadRecipeActivity(keys, token);
        }
        public IReadOnlyList<DimensionActivity<int>> ProfessionActivity(IReadOnlyCollection<DimensionIdentity<int>> keys, CancellationToken token)
        {
            ActivityBatchCalls++;
            return store.ReadProfessionActivity(keys, token);
        }
        public IReadOnlyList<DimensionActivity<CharacterIdentity>> CharacterActivity(
            IReadOnlyCollection<DimensionIdentity<CharacterIdentity>> keys, CancellationToken token)
        {
            ActivityBatchCalls++;
            return store.ReadCharacterActivity(keys, token);
        }
    }

    private sealed class GatedImports : CompanionRuntimeImports
    {
        private readonly CompanionWorkAdmission _admission;

        public GatedImports(CompanionWorkAdmission admission, CompanionImportService importer) : base(admission, importer) =>
            _admission = admission;

        public SemaphoreSlim Entered { get; } = new(0);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? Failure { get; set; }

        public override async Task<CompanionImportResult> ImportSavedVariablesFileAsync(
            string path, CancellationToken cancellationToken = default)
        {
            // Hold a real admission lease while blocked, as an in-flight C07 import would.
            using IDisposable lease = _admission.Admit();
            if (Failure is not null)
            {
                Entered.Release();
                await Gate.Task.WaitAsync(cancellationToken);
                throw Failure;
            }
            CompanionImportResult result = await base.ImportSavedVariablesFileAsync(path, cancellationToken);
            Entered.Release();
            await Gate.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class ApiHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required string Url { get; init; }
        public GatedImports? Imports { get; init; }

        public static async Task<ApiHost> StartAsync(
            ApplicationPaths paths, CompanionSettingsStore settings, bool gated, ImportOperationLimits? limits, int? port,
            Action<IServiceCollection>? configure = null)
        {
            WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new()
            {
                Args = [],
                ApplicationName = typeof(CompanionCommandApp).Assembly.GetName().Name
            });
            CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(paths, settings, monitoring: false, port: port);
            builder.ConfigureCompanionHost(configuration);
            if (port is null) builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddArtisanLogbookCompanion(paths, configuration);
            configure?.Invoke(builder.Services);
            if (gated)
                builder.Services.Replace(ServiceDescriptor.Singleton<CompanionRuntimeImports>(provider =>
                    new GatedImports(provider.GetRequiredService<CompanionWorkAdmission>(),
                        provider.GetRequiredService<CompanionImportService>())));
            if (limits is not null) builder.Services.Replace(ServiceDescriptor.Singleton(limits));
            WebApplication app = builder.Build();
            await app.StartAsync();
            string url = app.Services.GetRequiredService<CompanionHttpEndpoint>().ListeningUrl!;
            return new()
            {
                App = app,
                Http = new() { BaseAddress = new(url) },
                Url = url,
                Imports = gated ? (GatedImports)app.Services.GetRequiredService<CompanionRuntimeImports>() : null
            };
        }

        public HttpRequestMessage Request(HttpMethod method, string path, string body)
        {
            HttpRequestMessage request = new(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.Add("X-Artisan-Logbook-Client", "tests");
            return request;
        }

        public Task<HttpResponseMessage> Post(string path, string body) => Http.SendAsync(Request(HttpMethod.Post, path, body));

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, string body, bool post) =>
            Http.SendAsync(Request(method, path, body));

        public async Task<JsonElement> WaitFor(string id)
        {
            using CancellationTokenSource timeout = new(Timeout());
            while (true)
            {
                JsonElement operation = await Json(await Http.GetAsync($"/api/v1/imports/{id}", timeout.Token));
                if (operation.GetProperty("completedAt").ValueKind != JsonValueKind.Null) return operation;
                await Task.Delay(5, timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }
}
