using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.VectorData;
using Microsoft.IdentityModel.Tokens;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using CommunityToolkit.VectorData.InMemory;
using Xunit;

namespace DocIntel.Api.Tests;

public sealed class GoogleAuthAndIsolationTests
{
    private const string TestClientId = "test-google-client-id.apps.googleusercontent.com";

    [Fact]
    public async Task HealthLive_IsAccessibleWithoutAuthentication()
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AuthConfig_IsPublicAndReportsConfiguredClientId()
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/auth/config");
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("google", doc.RootElement.GetProperty("provider").GetString());
        Assert.True(doc.RootElement.GetProperty("configured").GetBoolean());
        Assert.Equal(TestClientId, doc.RootElement.GetProperty("clientId").GetString());
        Assert.False(doc.RootElement.GetProperty("restrictedAccess").GetBoolean());
    }

    [Fact]
    public async Task AuthConfig_ReportsUnconfigured_WhenClientIdEmpty()
    {
        await using var factory = new TestApiFactory(clientId: "");
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/auth/config");
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("configured").GetBoolean());
        Assert.Equal(string.Empty, doc.RootElement.GetProperty("clientId").GetString());
    }

    [Theory]
    [InlineData("GET", "/api/auth/me")]
    [InlineData("GET", "/api/documents")]
    [InlineData("POST", "/api/ask")]
    [InlineData("POST", "/api/ingest")]
    public async Task ProtectedEndpoints_Return401Json_WhenUnauthenticated(string method, string path)
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (path == "/api/ask")
        {
            request.Content = JsonContent.Create(new { question = "hello?" });
        }

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task AuthMe_ReturnsProfile_ForValidGoogleIdToken()
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        var token = factory.CreateToken(
            sub: "google-sub-alice",
            email: "alice@example.com",
            name: "Alice Smith",
            picture: "https://example.com/alice.png",
            hostedDomain: "example.com");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.GetAsync("/api/auth/me");
        response.EnsureSuccessStatusCode();

        var profile = await response.Content.ReadFromJsonAsync<AuthenticatedUser>();
        Assert.NotNull(profile);
        Assert.Equal("google-sub-alice", profile.UserId);
        Assert.Equal("alice@example.com", profile.Email);
        Assert.True(profile.EmailVerified);
        Assert.Equal("Alice Smith", profile.Name);
        Assert.Equal("https://example.com/alice.png", profile.Picture);
        Assert.Equal("example.com", profile.HostedDomain);
    }

    [Fact]
    public async Task AuthMe_Returns401_ForExpiredToken()
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        var expiredToken = factory.CreateToken(
            sub: "google-sub-alice",
            email: "alice@example.com",
            expiresAtUtc: DateTime.UtcNow.AddMinutes(-10));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", expiredToken);
        var response = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("expired", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuthMe_Returns401_ForWrongAudience()
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        var wrongAudToken = factory.CreateToken(
            sub: "google-sub-alice",
            email: "alice@example.com",
            audience: "other-app.apps.googleusercontent.com");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrongAudToken);
        var response = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AuthMe_Returns401_WhenServerClientIdIsNotConfigured()
    {
        await using var factory = new TestApiFactory(clientId: "");
        using var client = factory.CreateClient();

        var token = factory.CreateToken(sub: "google-sub-alice", email: "alice@example.com");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AuthMe_Returns403_WhenEmailNotVerified()
    {
        await using var factory = new TestApiFactory(TestClientId);
        using var client = factory.CreateClient();

        var token = factory.CreateToken(
            sub: "google-sub-unverified",
            email: "unverified@example.com",
            emailVerified: false);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("verified", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Allowlist_AllowedDomains_AllowsMatchingDomainAndForbidsOthers()
    {
        await using var factory = new TestApiFactory(
            TestClientId,
            allowedDomains: ["acme.com"]);

        using var client = factory.CreateClient();

        var acmeToken = factory.CreateToken(sub: "sub-1", email: "alice@acme.com", hostedDomain: "acme.com");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", acmeToken);
        var okResponse = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);

        var outsiderToken = factory.CreateToken(sub: "sub-2", email: "bob@other.org", hostedDomain: "other.org");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderToken);
        var forbiddenResponse = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResponse.StatusCode);
    }

    [Fact]
    public async Task Allowlist_EmptyPlaceholdersFromDockerCompose_AllowAnyVerifiedGoogleAccount()
    {
        await using var factory = new TestApiFactory(
            TestClientId,
            allowedDomains: [""],
            allowedEmails: ["   "]);

        using var client = factory.CreateClient();

        var token = factory.CreateToken(sub: "sub-any", email: "anyone@gmail.com");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.GetAsync("/api/auth/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ask_IsolatesVectorSearchStrictlyPerAuthenticatedUser()
    {
        var inMemoryStore = new InMemoryVectorStore();
        var collection = inMemoryStore.GetCollection<string, TextChunkRecord>("doc_intel");
        await collection.EnsureCollectionExistsAsync();

        var embedding = new ReadOnlyMemory<float>(Enumerable.Repeat(0.5f, TextChunkRecord.EmbeddingDimensions).ToArray());
        await collection.UpsertAsync(
        [
            new TextChunkRecord
            {
                Id = "chunk-alice-1",
                UserId = "google-sub-alice",
                DocumentId = "doc-alice",
                FileName = "alice-secret.txt",
                ChunkIndex = 0,
                Text = "Alice's secret project codename is Aurora.",
                Embedding = embedding
            },
            new TextChunkRecord
            {
                Id = "chunk-bob-1",
                UserId = "google-sub-bob",
                DocumentId = "doc-bob",
                FileName = "bob-secret.txt",
                ChunkIndex = 0,
                Text = "Bob's secret project codename is Zephyr.",
                Embedding = embedding
            }
        ]);

        await using var factory = new TestApiFactory(TestClientId, vectorStoreOverride: inMemoryStore);
        using var client = factory.CreateClient();

        // Alice should only see Alice's document chunks
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.CreateToken(sub: "google-sub-alice", email: "alice@example.com"));

        var aliceResponse = await client.PostAsJsonAsync("/api/ask", new { question = "What is the codename?" });
        aliceResponse.EnsureSuccessStatusCode();
        using (var aliceJson = JsonDocument.Parse(await aliceResponse.Content.ReadAsStringAsync()))
        {
            var answer = aliceJson.RootElement.GetProperty("answer").GetString()!;
            Assert.Contains("Aurora", answer);
            Assert.DoesNotContain("Zephyr", answer);

            var sources = aliceJson.RootElement.GetProperty("sources").EnumerateArray().ToList();
            Assert.Single(sources);
            Assert.Equal("alice-secret.txt", sources[0].GetProperty("fileName").GetString());
        }

        // Bob should only see Bob's document chunks
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.CreateToken(sub: "google-sub-bob", email: "bob@example.com"));

        var bobResponse = await client.PostAsJsonAsync("/api/ask", new { question = "What is the codename?" });
        bobResponse.EnsureSuccessStatusCode();
        using (var bobJson = JsonDocument.Parse(await bobResponse.Content.ReadAsStringAsync()))
        {
            var answer = bobJson.RootElement.GetProperty("answer").GetString()!;
            Assert.Contains("Zephyr", answer);
            Assert.DoesNotContain("Aurora", answer);

            var sources = bobJson.RootElement.GetProperty("sources").EnumerateArray().ToList();
            Assert.Single(sources);
            Assert.Equal("bob-secret.txt", sources[0].GetProperty("fileName").GetString());
        }

        // Charlie (no ingested documents) should receive "I don't know." with zero sources
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            factory.CreateToken(sub: "google-sub-charlie", email: "charlie@example.com"));

        var charlieResponse = await client.PostAsJsonAsync("/api/ask", new { question = "What is the codename?" });
        charlieResponse.EnsureSuccessStatusCode();
        using (var charlieJson = JsonDocument.Parse(await charlieResponse.Content.ReadAsStringAsync()))
        {
            Assert.Equal("I don't know.", charlieJson.RootElement.GetProperty("answer").GetString());
            Assert.Empty(charlieJson.RootElement.GetProperty("sources").EnumerateArray());
        }
    }

    [Fact]
    public void ChromaFilterBuilder_TranslatesUserIdEqualityAndRejectsUnsupportedExpressions()
    {
        var userId = "google-sub-42";
        var where = ChromaFilterBuilder.BuildWhereFilter(r => r.UserId == userId);

        var json = JsonSerializer.Serialize(where);
        Assert.Equal("""{"userId":{"$eq":"google-sub-42"}}""", json);

        Assert.Throws<NotSupportedException>(() =>
            ChromaFilterBuilder.BuildWhereFilter(r => r.FileName.Contains("secret")));
    }

    [Fact]
    public async Task ChromaVectorCollection_SendsUserIdOnUpsertAndWhereClauseOnSearch()
    {
        string? capturedUpsertBody = null;
        string? capturedQueryBody = null;

        var handler = new StubHttpMessageHandler((req, body) =>
        {
            var uri = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && uri.EndsWith("collections/doc_intel", StringComparison.Ordinal))
            {
                return JsonResponse("""{"id":"col-1","name":"doc_intel"}""");
            }
            if (req.Method == HttpMethod.Post && uri.EndsWith("collections/col-1/upsert", StringComparison.Ordinal))
            {
                capturedUpsertBody = body;
                return JsonResponse("{}");
            }
            if (req.Method == HttpMethod.Post && uri.EndsWith("collections/col-1/query", StringComparison.Ordinal))
            {
                capturedQueryBody = body;
                return JsonResponse("""
                    {
                      "ids": [["chunk-1"]],
                      "documents": [["Private note"]],
                      "metadatas": [[{"userId":"google-sub-alice","documentId":"doc-1","fileName":"note.txt","chunkIndex":0}]],
                      "distances": [[0.1]]
                    }
                    """);
            }

            throw new InvalidOperationException($"Unexpected Chroma request: {req.Method} {uri}");
        });

        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://chroma.local/api/v2/tenants/default_tenant/databases/default_database/")
        };

        var store = new ChromaVectorStore(httpClient);
        var col = store.GetCollection<string, TextChunkRecord>("doc_intel");

        var vec = new ReadOnlyMemory<float>([0.1f, 0.2f]);
        await col.UpsertAsync(new TextChunkRecord
        {
            Id = "chunk-1",
            UserId = "google-sub-alice",
            DocumentId = "doc-1",
            FileName = "note.txt",
            ChunkIndex = 0,
            Text = "Private note",
            Embedding = vec
        });

        Assert.NotNull(capturedUpsertBody);
        Assert.Contains("\"userId\":\"google-sub-alice\"", capturedUpsertBody);

        var targetUser = "google-sub-alice";
        var results = new List<VectorSearchResult<TextChunkRecord>>();
        await foreach (var item in col.SearchAsync(vec, 3, new VectorSearchOptions<TextChunkRecord>
        {
            Filter = r => r.UserId == targetUser
        }))
        {
            results.Add(item);
        }

        Assert.NotNull(capturedQueryBody);
        Assert.Contains("\"where\":{\"userId\":{\"$eq\":\"google-sub-alice\"}}", capturedQueryBody);
        Assert.Single(results);
        Assert.Equal("google-sub-alice", results[0].Record.UserId);
    }

    private sealed class TestApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _clientId;
        private readonly string[] _allowedDomains;
        private readonly string[] _allowedEmails;
        private readonly VectorStore? _vectorStoreOverride;
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly RsaSecurityKey _signingKey;

        public TestApiFactory(
            string clientId,
            string[]? allowedDomains = null,
            string[]? allowedEmails = null,
            VectorStore? vectorStoreOverride = null)
        {
            _clientId = clientId;
            _allowedDomains = allowedDomains ?? [];
            _allowedEmails = allowedEmails ?? [];
            _vectorStoreOverride = vectorStoreOverride;
            _signingKey = new RsaSecurityKey(_rsa) { KeyId = "test-google-key" };
        }

        public string CreateToken(
            string sub,
            string email,
            bool emailVerified = true,
            string name = "Test User",
            string? picture = null,
            string? hostedDomain = null,
            string? audience = null,
            string issuer = GoogleAuthDefaults.Authority,
            DateTime? expiresAtUtc = null)
        {
            var claims = new List<Claim>
            {
                new("sub", sub),
                new("email", email),
                new("email_verified", emailVerified ? "true" : "false"),
                new("name", name)
            };

            if (!string.IsNullOrEmpty(picture))
                claims.Add(new Claim("picture", picture));
            if (!string.IsNullOrEmpty(hostedDomain))
                claims.Add(new Claim("hd", hostedDomain));

            var now = DateTime.UtcNow;
            var expires = expiresAtUtc ?? now.AddHours(1);
            var notBefore = expires < now ? expires.AddMinutes(-5) : now.AddMinutes(-1);

            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: audience ?? (string.IsNullOrEmpty(_clientId) ? TestClientId : _clientId),
                claims: claims,
                notBefore: notBefore,
                expires: expires,
                signingCredentials: new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256));

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");

            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Authentication:Google:ClientId"] = _clientId,
                    ["Authentication:Google:RequireVerifiedEmail"] = "true"
                };

                for (var i = 0; i < _allowedDomains.Length; i++)
                    settings[$"Authentication:Google:AllowedDomains:{i}"] = _allowedDomains[i];

                for (var i = 0; i < _allowedEmails.Length; i++)
                    settings[$"Authentication:Google:AllowedEmails:{i}"] = _allowedEmails[i];

                configBuilder.AddInMemoryCollection(settings);
            });

            builder.ConfigureServices(services =>
            {
                // Keep all real GoogleAuthOptions / TokenValidationParameters checks, but swap out
                // live Google JWKS discovery for our local RSA test signing key.
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Authority = null;
                    options.MetadataAddress = null!;
                    options.Configuration = null;
                    options.TokenValidationParameters.IssuerSigningKey = _signingKey;
                    options.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
                });

                if (_vectorStoreOverride is not null)
                {
                    services.RemoveAll<VectorStore>();
                    services.AddSingleton(_vectorStoreOverride);
                }

                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new StubEmbeddingGenerator());

                services.RemoveAll<IChatCompletionService>();
                services.AddSingleton<IChatCompletionService>(new EchoContextChatService());
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _rsa.Dispose();
            }
        }
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var vector = Enumerable.Repeat(0.5f, TextChunkRecord.EmbeddingDimensions).ToArray();
            var list = values.Select(_ => new Embedding<float>(vector)).ToList();
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class EchoContextChatService : IChatCompletionService
    {
        public IReadOnlyDictionary<string, object?> Attributes { get; } = new Dictionary<string, object?>();

        public Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default)
        {
            var userPrompt = chatHistory.LastOrDefault()?.Content ?? string.Empty;
            IReadOnlyList<ChatMessageContent> result = [new ChatMessageContent(AuthorRole.Assistant, userPrompt)];
            return Task.FromResult(result);
        }

        public IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
            ChatHistory chatHistory,
            PromptExecutionSettings? executionSettings = null,
            Kernel? kernel = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}
