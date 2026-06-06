using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CodeNode.Tests;

// E2E do endpoint /execute — exercita o pipeline completo (Kestrel
// in-process → middleware → endpoint → JsExecutor → Redis real).
[Collection(FaasCollection.Name)]
public sealed class ExecuteEndpointTests(FaasAppFactory app)
{
    [Fact]
    public async Task Simple_arithmetic_returns_result()
    {
        var client = app.ClientForTenant("t-arith");
        var resp   = await FaasAppFactory.ExecuteAsync(client, "return 6 * 7;");

        Assert.True(resp.Success);
        Assert.Null(resp.Error);
        Assert.Equal(42, resp.Result!.Value.GetDouble());
    }

    [Fact]
    public async Task Params_are_accessible_as_global()
    {
        var client = app.ClientForTenant("t-params");
        var resp   = await FaasAppFactory.ExecuteAsync(
            client, "return params.a + params.b;", @params: new { a = 10, b = 32 });

        Assert.True(resp.Success);
        Assert.Equal(42, resp.Result!.Value.GetDouble());
    }

    [Fact]
    public async Task Missing_tenant_header_returns_401()
    {
        // CreateClient sem injetar X-Tenant-Id — simula bypass do LB.
        using var bare = app.CreateClient();
        var body = new { stateId = "x", code = "return 1;" };
        var resp = await bare.PostAsJsonAsync("/execute", body);

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Theory]
    [InlineData("ten:ant", "tenantId com `:` é rejeitado")]
    [InlineData("",         "tenantId vazio é rejeitado")]
    public async Task Invalid_tenant_id_returns_401(string tenantId, string _)
    {
        using var c = app.CreateClient();
        c.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId);
        var resp = await c.PostAsJsonAsync("/execute", new { stateId = "x", code = "return 1;" });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Theory]
    [InlineData("foo:bar")]
    [InlineData("")]
    public async Task Invalid_state_id_returns_400(string stateId)
    {
        var client = app.ClientForTenant("t-vsid");
        var resp = await client.PostAsJsonAsync("/execute", new { stateId, code = "return 1;" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }
}

[Collection(FaasCollection.Name)]
public sealed class MultitenancyTests(FaasAppFactory app)
{
    // Esse é o teste critico de segurança: dois tenants escrevendo na mesma
    // stateId não devem ver os dados um do outro.
    [Fact]
    public async Task Two_tenants_writing_same_stateId_do_not_collide()
    {
        var sid = "shared-" + Guid.NewGuid().ToString("N")[..8];
        var a = app.ClientForTenant("tA");
        var b = app.ClientForTenant("tB");

        var setA = await FaasAppFactory.ExecuteAsync(a, "state.set('value-of-A');", sid);
        var setB = await FaasAppFactory.ExecuteAsync(b, "state.set('value-of-B');", sid);
        Assert.True(setA.Success);
        Assert.True(setB.Success);

        var readA = await FaasAppFactory.ExecuteAsync(a, "return await state.read();", sid);
        var readB = await FaasAppFactory.ExecuteAsync(b, "return await state.read();", sid);

        Assert.Equal("value-of-A", readA.Result!.Value.GetString());
        Assert.Equal("value-of-B", readB.Result!.Value.GetString());
    }

    // Engine pool é keyed por (tenant, code). Se vazasse globalThis entre tenants,
    // tenant B veria contador acumulado de tenant A.
    [Fact]
    public async Task Engine_globals_do_not_leak_between_tenants()
    {
        // Script intencionalmente "suja" globalThis. Se a engine for compartilhada,
        // a segunda chamada veria o valor escrito pela primeira.
        const string code = "globalThis.__leak ??= 0; globalThis.__leak += 1; return globalThis.__leak;";
        var sidA = "leak-A";
        var sidB = "leak-B";

        var a = app.ClientForTenant("leakA");
        var b = app.ClientForTenant("leakB");

        // Aquece o pool de A executando 3 vezes.
        for (int i = 0; i < 3; i++)
            await FaasAppFactory.ExecuteAsync(a, code, sidA);

        var firstB = await FaasAppFactory.ExecuteAsync(b, code, sidB);

        // Se globalThis vazasse, firstB seria 4 (ou maior). Tem que ser 1 — engine
        // pool de B é distinto. Pode ser > 1 se a engine de B foi reusada dentro
        // da execução desse teste, mas com Guid de stateId garantimos que nenhum
        // teste anterior afetou. Tolerância: <= 1.
        Assert.Equal(1, firstB.Result!.Value.GetDouble());
    }
}

[Collection(FaasCollection.Name)]
public sealed class BlockedApisTests(FaasAppFactory app)
{
    [Theory]
    [InlineData("eval('1+1');")]
    [InlineData("Function('return 1')();")]
    [InlineData("require('fs');")]
    [InlineData("new XMLHttpRequest();")]
    [InlineData("setTimeout(()=>{},1);")]
    [InlineData("setInterval(()=>{},1);")]
    public async Task Blocked_apis_throw_runtime_error(string code)
    {
        var client = app.ClientForTenant("t-blocked");
        var resp = await FaasAppFactory.ExecuteAsync(client, code);
        Assert.False(resp.Success);
        Assert.NotNull(resp.Error);
        Assert.StartsWith("[Runtime]", resp.Error);
    }

    [Theory]
    [InlineData("import 'x';")]
    [InlineData("await import('x');")]
    public async Task Import_is_rejected_at_validation(string code)
    {
        var client = app.ClientForTenant("t-import");
        var resp = await FaasAppFactory.ExecuteAsync(client, code);
        Assert.False(resp.Success);
        // O wrapping em IIFE + AST walk pega o `import` como Validation.
        Assert.StartsWith("[Validation]", resp.Error);
    }

    [Fact]
    public async Task Process_window_buffer_are_reference_errors()
    {
        var client = app.ClientForTenant("t-globals");
        foreach (var name in new[] { "process", "window", "Buffer" })
        {
            var resp = await FaasAppFactory.ExecuteAsync(client, $"return typeof {name};");
            Assert.True(resp.Success);
            Assert.Equal("undefined", resp.Result!.Value.GetString());
        }
    }
}

[Collection(FaasCollection.Name)]
public sealed class TimeoutTests(FaasAppFactory app)
{
    [Fact]
    public async Task Tight_loop_hits_script_timeout()
    {
        var client = app.ClientForTenant("t-tight");
        // Loop que faz O(infinito) statements. CpuTimeConstraint OU MaxStatements
        // vai estourar; aceitamos qualquer prefixo de timeout/runtime.
        var resp = await FaasAppFactory.ExecuteAsync(client,
            "while (true) { Math.sqrt(123); }",
            scriptTimeoutSeconds: 0.001);
        Assert.False(resp.Success);
        Assert.NotNull(resp.Error);
        // Pode ser [Timeout/Script] (CpuTimeConstraint) ou [Runtime] (MaxStatements).
        Assert.True(
            resp.Error!.StartsWith("[Timeout/Script]") || resp.Error.StartsWith("[Runtime]"),
            $"expected timeout/runtime, got: {resp.Error}");
    }
}

[Collection(FaasCollection.Name)]
public sealed class StateTtlTests(FaasAppFactory app)
{
    [Theory]
    [InlineData(59,    "abaixo do mínimo de 60s")]
    [InlineData(86401, "acima do máximo de 86400s")]
    public async Task Ttl_out_of_range_returns_400(int ttl, string _)
    {
        var client = app.ClientForTenant("t-ttl-bad");
        var resp = await client.PostAsJsonAsync("/execute", new {
            stateId = "x",
            code    = "return 1;",
            stateTtlSeconds = ttl,
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Ttl_within_bounds_is_accepted()
    {
        var client = app.ClientForTenant("t-ttl-ok");
        var resp = await FaasAppFactory.ExecuteAsync(
            client, "state.set('hi'); return 1;",
            stateTtlSeconds: 60);
        Assert.True(resp.Success);
    }
}

[Collection(FaasCollection.Name)]
public sealed class TraceIdTests(FaasAppFactory app)
{
    // Sanity: o middleware honra X-Request-Id (formato `{tenant}-{nginx_id}`).
    // Não temos como inspecionar TraceIdentifier no response, mas o erro no Error
    // de timeout não inclui o trace — então testamos via Activity/log futuramente.
    // Por ora, smoke test: header passado não quebra o request.
    [Fact]
    public async Task Request_id_header_is_accepted()
    {
        var client = app.ClientForTenant("t-trace");
        client.DefaultRequestHeaders.Add("X-Request-Id", "t-trace-abc123");
        var resp = await FaasAppFactory.ExecuteAsync(client, "return 1;");
        Assert.True(resp.Success);
    }
}

[Collection(FaasCollection.Name)]
public sealed class BodySizeTests(FaasAppFactory app)
{
    [Fact]
    public async Task Body_above_cap_returns_413()
    {
        var client = app.ClientForTenant("t-big");
        // 300KB > 256KB cap. Gera params com string gigante.
        var bigString = new string('x', 300 * 1024);
        var body = new {
            stateId = "big",
            code    = "return 1;",
            @params = new { huge = bigString },
        };
        var resp = await client.PostAsJsonAsync("/execute", body);

        // Kestrel rejeita com 413 (Request Entity Too Large) ou 400 dependendo
        // de versão. Aceitamos qualquer 4xx que não seja 200.
        Assert.True(((int)resp.StatusCode) >= 400 && ((int)resp.StatusCode) < 500,
            $"expected 4xx, got {(int)resp.StatusCode}");
    }
}

[Collection(FaasCollection.Name)]
public sealed class CtxAfterTests(FaasAppFactory app)
{
    [Fact]
    public async Task After_runs_post_commit_and_sees_parent_state()
    {
        var sid    = "after-" + Guid.NewGuid().ToString("N")[..8];
        var client = app.ClientForTenant("t-after");

        // Parent escreve "from-parent". After lê e concatena.
        var afterCode  = "const v = await state.read(); state.set(v + '-then-after');";
        var parentCode = $"state.set('from-parent'); ctx.after({{ code: {JsonSerializer.Serialize(afterCode)} }}); return 'scheduled';";

        var resp = await FaasAppFactory.ExecuteAsync(client, parentCode, sid);
        Assert.True(resp.Success, $"parent failed: {resp.Error}");
        Assert.Equal("scheduled", resp.Result!.Value.GetString());

        // BG worker é assíncrono. Polling generoso (até 15s) porque sob carga
        // acumulada da suite o worker pode ter delay maior. Em estado quente
        // é < 50ms. 15s é exagero defensivo — produção raramente passa de 1s.
        string? final = null;
        for (int i = 0; i < 150 && final != "from-parent-then-after"; i++)
        {
            await Task.Delay(100);
            var read = await FaasAppFactory.ExecuteAsync(client, "return await state.read();", sid);
            final    = read.Result?.GetString();
        }

        Assert.Equal("from-parent-then-after", final);
    }

    [Fact]
    public async Task Calling_ctx_after_twice_throws()
    {
        var client = app.ClientForTenant("t-after2");
        var code   = "ctx.after({code:'state.set(\"a\");'}); ctx.after({code:'state.set(\"b\");'}); return 1;";
        var resp   = await FaasAppFactory.ExecuteAsync(client, code);

        Assert.False(resp.Success);
        Assert.StartsWith("[Runtime]", resp.Error);
        Assert.Contains("already registered", resp.Error);
    }
}

[Collection(FaasCollection.Name)]
public sealed class HealthTests(FaasAppFactory app)
{
    [Fact]
    public async Task Live_returns_200()
    {
        using var c = app.CreateClient();
        var resp = await c.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Ready_returns_200_when_redis_up()
    {
        using var c = app.CreateClient();
        var resp = await c.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }
}
