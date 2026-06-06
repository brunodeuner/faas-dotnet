using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace CodeNode.Tests;

// Spin-up de Redis real (via Testcontainers) + WebApplicationFactory que
// inicia a API in-process apontando pra esse Redis. Compartilhada entre tests
// via xUnit IAsyncLifetime collection fixture — uma instância por suite.
//
// Limitações documentadas:
//   - Não exercita o LB (nginx). JWT/rate-limit não são testados aqui.
//   - Não exercita os 3 pods (single-process). LB-round-robin não aplicável.
//   - X-Tenant-Id é injetado direto pelos tests (mimicando o que o LB faz).
//
// Para tests do LB, ver `infra/k6/` (load tests) ou rodar docker-compose
// completo manualmente e mirar nele.
public sealed class FaasAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder()
        .WithImage("redis:7-alpine")
        .WithCleanUp(true)
        .Build();

    public async Task InitializeAsync()
    {
        await _redis.StartAsync();
        // Força build do TestServer agora pra que falhas de startup apareçam
        // em InitializeAsync (mais legível que numa primeira chamada HTTP).
        _ = Server;

        // Warmup do executor: a primeira execução JIT-a o engine do Jint, parser
        // Acornima, source-gen JSON, etc. — pode levar 10-30ms. Sem warmup,
        // tests com scriptTimeout apertado (10ms) falham na primeira request,
        // mesmo sendo scripts triviais. Em produção o startup probe do k8s
        // cobre isso (initialDelaySeconds + failureThreshold).
        using var warm = ClientForTenant("warmup");
        await ExecuteAsync(warm, "ctx.after({code:'return 1;'}); return 1;", "warm");
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
        await _redis.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Redis:ConnectionString"] = _redis.GetConnectionString(),
            });
        });
    }

    // ── Test helpers ──────────────────────────────────────────────────────────

    public HttpClient ClientForTenant(string tenantId)
    {
        var c = CreateClient();
        // O middleware do app trusta o header X-Tenant-Id (setado pelo LB em prod).
        // Aqui injetamos direto, simulando o LB.
        c.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId);
        return c;
    }

    // Helper: monta um POST /execute e parseia resposta tipada.
    // Default scriptTimeoutSeconds = 0.01 (max permitido) pra dar folga em
    // tests que exercitam erros — o default da API é 0.001s (mínimo), apertado
    // demais pra exception-path em IIFE async.
    public static async Task<ExecuteResponse> ExecuteAsync(
        HttpClient client,
        string code,
        string stateId = "test",
        object? @params = null,
        double? scriptTimeoutSeconds = 0.01,
        int?    stateTtlSeconds = null)
    {
        var body = new
        {
            stateId,
            code,
            @params,
            scriptTimeoutSeconds,
            stateTtlSeconds,
        };
        var resp = await client.PostAsJsonAsync("/execute", body);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<ExecuteResponse>(raw, JsonOpts)!;
    }

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
    };
}

// Mirror dos contratos do app — duplicados pra não depender de `Program.cs`
// internals. Mantém os testes resilientes a mudança de visibilidade.
public sealed record ExecuteResponse(bool Success, JsonElement? Result, string? Error, CostInfo Cost);
public sealed record CostInfo(long MemoryUsedBytes, double ScriptTimeSeconds, double TotalTimeSeconds, int Units);
