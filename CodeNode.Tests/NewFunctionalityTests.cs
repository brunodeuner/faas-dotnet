using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CodeNode.Tests;

// ── State: tipos e edge cases ────────────────────────────────────────────────
[Collection(FaasCollection.Name)]
public sealed class StateValueTypesTests(FaasAppFactory app)
{
    [Fact]
    public async Task State_set_string_round_trips()
    {
        var sid = "st-str-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-str");
        await FaasAppFactory.ExecuteAsync(c, "state.set('hello world');", sid);
        var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
        Assert.Equal("hello world", read.Result!.Value.GetString());
    }

    // Crítico pro AOT: usa Jint JSON serializer (não System.Text.Json reflection).
    [Fact]
    public async Task State_set_object_serializes_to_json()
    {
        var sid = "st-obj-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-obj");
        await FaasAppFactory.ExecuteAsync(c, "state.set({a:1, b:[2,3], c:'x'});", sid);
        var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
        var json = read.Result!.Value.GetString();
        Assert.NotNull(json);
        // Ordem das chaves no JSON serializado do Jint é determinística por
        // insertion order.
        Assert.Contains("\"a\":1", json);
        Assert.Contains("\"b\":[2,3]", json);
        Assert.Contains("\"c\":\"x\"", json);
    }

    [Fact]
    public async Task State_set_number_serializes()
    {
        var sid = "st-num-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-num");
        await FaasAppFactory.ExecuteAsync(c, "state.set(42);", sid);
        var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
        Assert.Equal("42", read.Result!.Value.GetString());
    }

    [Fact]
    public async Task State_set_boolean_serializes()
    {
        var sid = "st-bool-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-bool");
        await FaasAppFactory.ExecuteAsync(c, "state.set(true);", sid);
        var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
        Assert.Equal("true", read.Result!.Value.GetString());
    }

    [Fact]
    public async Task State_set_null_writes_empty_string()
    {
        var sid = "st-null-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-null");
        await FaasAppFactory.ExecuteAsync(c, "state.set(null);", sid);
        var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
        Assert.Equal("", read.Result!.Value.GetString());
    }

    [Fact]
    public async Task State_read_unset_returns_null()
    {
        var sid = "st-empty-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-empty");
        var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
        // null no Redis vira JsonValueKind.Null no JsonElement do Result.
        Assert.True(
            read.Result is null || read.Result.Value.ValueKind == JsonValueKind.Null,
            $"esperado null, recebeu: {read.Result?.ValueKind}");
    }

    // Pending writes within same execution são visíveis no próprio script
    // (sem ida ao Redis). Testa a otimização da StateSession.
    [Fact]
    public async Task State_read_sees_own_write_within_same_execution()
    {
        var sid = "st-self-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-self");
        var resp = await FaasAppFactory.ExecuteAsync(c,
            "state.set('within'); return await state.read();", sid);
        Assert.Equal("within", resp.Result!.Value.GetString());
    }

    // Round-trip clássico: read → parse → modify → set.
    [Fact]
    public async Task State_object_round_trip_increments_counter()
    {
        var sid = "st-rt-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-st-rt");
        const string code =
            "const s = JSON.parse(await state.read() ?? '{}');" +
            "s.n = (s.n ?? 0) + 1;" +
            "state.set(s);" +
            "return s.n;";

        for (int i = 1; i <= 3; i++)
        {
            var resp = await FaasAppFactory.ExecuteAsync(c, code, sid);
            Assert.Equal(i, resp.Result!.Value.GetInt32());
        }
    }
}

// ── ctx.after: validação detalhada + caminhos ────────────────────────────────
[Collection(FaasCollection.Name)]
public sealed class CtxAfterValidationTests(FaasAppFactory app)
{
    [Fact]
    public async Task After_with_params_object_passes_through()
    {
        var sid    = "af-params-" + Guid.NewGuid().ToString("N")[..8];
        var resSid = sid + "-result";
        var c      = app.ClientForTenant("t-af-params");

        var afterCode = "state.set(params.payload);";
        var parent    = $"ctx.after({{ code: {JsonSerializer.Serialize(afterCode)}, " +
                        $"params: {{ payload: {{x:99, name:'foo'}} }}, " +
                        $"stateId: {JsonSerializer.Serialize(resSid)} }}); return 1;";

        var parentResp = await FaasAppFactory.ExecuteAsync(c, parent, sid);
        Assert.True(parentResp.Success, parentResp.Error);

        string? final = null;
        for (int i = 0; i < 150 && string.IsNullOrEmpty(final); i++)
        {
            await Task.Delay(100);
            var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", resSid);
            final    = read.Result?.GetString();
        }

        Assert.NotNull(final);
        Assert.Contains("\"x\":99", final);
        Assert.Contains("\"name\":\"foo\"", final);
    }

    [Fact]
    public async Task After_stateId_defaults_to_parent()
    {
        var sid = "af-def-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-af-def");

        // Parent escreve "P"; after concatena "P-A". Sem stateId no opts →
        // herda o stateId do parent. State final = "P-A".
        var afterCode = "const v = await state.read(); state.set(v + '-A');";
        var parent    = "state.set('P'); ctx.after({code: " +
                        JsonSerializer.Serialize(afterCode) + "}); return 1;";

        await FaasAppFactory.ExecuteAsync(c, parent, sid);

        string? final = null;
        for (int i = 0; i < 150 && final != "P-A"; i++)
        {
            await Task.Delay(100);
            var read = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
            final    = read.Result?.GetString();
        }
        Assert.Equal("P-A", final);
    }

    [Fact]
    public async Task After_explicit_stateId_overrides_parent()
    {
        var pSid = "af-p-"  + Guid.NewGuid().ToString("N")[..8];
        var aSid = "af-a-"  + Guid.NewGuid().ToString("N")[..8];
        var c    = app.ClientForTenant("t-af-explicit");

        var parent = "state.set('parent-state'); " +
                     "ctx.after({code:'state.set(\\\"after-state\\\");', " +
                     $"stateId:{JsonSerializer.Serialize(aSid)}}}); return 1;";
        await FaasAppFactory.ExecuteAsync(c, parent, pSid);

        string? aFinal = null;
        for (int i = 0; i < 150 && aFinal != "after-state"; i++)
        {
            await Task.Delay(100);
            var r = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", aSid);
            aFinal = r.Result?.GetString();
        }

        // Parent stateId mantém só o write do parent (after foi pra outro stateId).
        var pRead = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", pSid);
        Assert.Equal("parent-state", pRead.Result!.Value.GetString());
        Assert.Equal("after-state",  aFinal);
    }

    // Sub-script NÃO tem `ctx` injetado (previne recursão/loop infinito).
    // Hoje a guard é: InjectContext só rola se !isBackground em ExecuteAsync.
    [Fact]
    public async Task Sub_script_does_not_have_ctx_global()
    {
        var sid = "no-ctx-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-no-ctx");

        // Sub-script escreve no state o typeof de ctx. Se ctx estivesse
        // injetado, daria 'object'. Sem injeção, é 'undefined'.
        var subCode = "state.set('typeof-ctx-is-' + typeof ctx);";
        var parent  = "ctx.after({code:" + JsonSerializer.Serialize(subCode) + "}); return 1;";
        await FaasAppFactory.ExecuteAsync(c, parent, sid);

        string? final = null;
        for (int i = 0; i < 150 && final != "typeof-ctx-is-undefined"; i++)
        {
            await Task.Delay(100);
            var r = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
            final = r.Result?.GetString();
        }
        Assert.Equal("typeof-ctx-is-undefined", final);
    }

    [Fact]
    public async Task After_invalid_timeout_throws_in_parent()
    {
        var c    = app.ClientForTenant("t-af-bad");
        var bad  = "ctx.after({code:'return 1;', scriptTimeoutSeconds: 1.0}); return 1;";
        var resp = await FaasAppFactory.ExecuteAsync(c, bad);

        Assert.False(resp.Success);
        Assert.StartsWith("[Runtime]", resp.Error);
        Assert.Contains("scriptTimeoutSeconds", resp.Error);
    }

    // Anti-spoof: opts.tenantId deve ser IGNORADO (tenantId vem do parent).
    // Mesmo passando "tenantId":"evil", o sub-script roda sob o tenant do parent.
    [Fact]
    public async Task After_cannot_spoof_tenant_via_opts()
    {
        var sid = "no-spoof-" + Guid.NewGuid().ToString("N")[..8];
        var c   = app.ClientForTenant("t-real");

        // Tenta spoofar pra tenant "evil"; ctx.after deve usar "t-real".
        var subCode = "state.set('written');";
        var parent  = "ctx.after({tenantId:'evil', code:" +
                       JsonSerializer.Serialize(subCode) + "}); return 1;";
        await FaasAppFactory.ExecuteAsync(c, parent, sid);

        // O sub-script rodou sob t-real. Lendo com t-real deve achar.
        string? final = null;
        for (int i = 0; i < 150 && final != "written"; i++)
        {
            await Task.Delay(100);
            var r = await FaasAppFactory.ExecuteAsync(c, "return await state.read();", sid);
            final = r.Result?.GetString();
        }
        Assert.Equal("written", final);

        // O tenant "evil" não tem nada nesse stateId.
        var evil = app.ClientForTenant("evil");
        var evilRead = await FaasAppFactory.ExecuteAsync(evil, "return await state.read();", sid);
        Assert.True(evilRead.Result is null || evilRead.Result.Value.ValueKind == JsonValueKind.Null);
    }
}

// ── Limits validation ────────────────────────────────────────────────────────
[Collection(FaasCollection.Name)]
public sealed class LimitsValidationTests(FaasAppFactory app)
{
    [Theory]
    [InlineData(31 * 1024)]    // abaixo do min (32 KiB)
    [InlineData(65 * 1024)]    // acima do max (64 KiB)
    public async Task MemoryLimit_out_of_range_returns_400(long bytes)
    {
        var c = app.ClientForTenant("t-mem-bad");
        var resp = await c.PostAsJsonAsync("/execute", new {
            stateId = "x", code = "return 1;", memoryLimitBytes = bytes,
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Theory]
    [InlineData(0.0009)]   // abaixo de 0.001
    [InlineData(0.011)]    // acima de 0.010
    public async Task ScriptTimeout_out_of_range_returns_400(double sec)
    {
        var c = app.ClientForTenant("t-st-bad");
        var resp = await c.PostAsJsonAsync("/execute", new {
            stateId = "x", code = "return 1;", scriptTimeoutSeconds = sec,
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Theory]
    [InlineData(0.0009)]
    [InlineData(120.1)]
    public async Task TotalTimeout_out_of_range_returns_400(double sec)
    {
        var c = app.ClientForTenant("t-tt-bad");
        var resp = await c.PostAsJsonAsync("/execute", new {
            stateId = "x", code = "return 1;", totalTimeoutSeconds = sec,
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task TotalTimeout_smaller_than_ScriptTimeout_returns_400()
    {
        var c = app.ClientForTenant("t-tt-st");
        var resp = await c.PostAsJsonAsync("/execute", new {
            stateId = "x", code = "return 1;",
            scriptTimeoutSeconds = 0.01,
            totalTimeoutSeconds  = 0.005,
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Empty_code_returns_400()
    {
        var c = app.ClientForTenant("t-empty");
        var resp = await c.PostAsJsonAsync("/execute", new {
            stateId = "x", code = "",
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Code_above_5000_chars_returns_validation_error()
    {
        var c = app.ClientForTenant("t-big-code");
        // Code > 5000 chars: ValidateCode rejeita.
        var big = new string('a', 5001).Replace("aaa", "let ").Substring(0, 5001);
        // Constrói um script grande mas sintaticamente válido (linhas de noop).
        var code = string.Concat(Enumerable.Repeat("let _=1; ", 600)) + " return 1;";
        Assert.True(code.Length > 5000);
        var resp = await FaasAppFactory.ExecuteAsync(c, code);
        Assert.False(resp.Success);
        Assert.StartsWith("[Validation]", resp.Error);
    }
}

// ── Health, observabilidade e endpoints ─────────────────────────────────────
[Collection(FaasCollection.Name)]
public sealed class ObservabilityTests(FaasAppFactory app)
{
    [Fact]
    public async Task Metrics_endpoint_exposes_faas_metrics()
    {
        using var c = app.CreateClient();
        // Gera 1 request com sucesso pra ter métrica registrada
        var t = app.ClientForTenant("t-metrics");
        await FaasAppFactory.ExecuteAsync(t, "return 1;");

        var resp = await c.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Contains("faas_requests_total", body);
        Assert.Contains("faas_script_duration_seconds", body);
        Assert.Contains("faas_compute_units_total", body);
    }

    [Fact]
    public async Task Debug_memory_returns_valid_structure()
    {
        using var c = app.CreateClient();
        var resp = await c.GetAsync("/debug/memory");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("process", out _));
        Assert.True(json.TryGetProperty("gc", out var gc));
        Assert.True(json.TryGetProperty("caches", out _));

        Assert.True(gc.TryGetProperty("heapSizeMiB", out _));
        Assert.True(gc.TryGetProperty("gen0Count", out _));
    }
}

// ── Cost / Compute Units ─────────────────────────────────────────────────────
[Collection(FaasCollection.Name)]
public sealed class CostTests(FaasAppFactory app)
{
    [Fact]
    public async Task Cost_includes_script_and_total_time()
    {
        var c = app.ClientForTenant("t-cost");
        var resp = await FaasAppFactory.ExecuteAsync(c, "return 1;");

        Assert.True(resp.Success);
        Assert.True(resp.Cost.ScriptTimeSeconds >= 0);
        Assert.True(resp.Cost.TotalTimeSeconds  >= resp.Cost.ScriptTimeSeconds);
        Assert.True(resp.Cost.Units >= 1);
        Assert.Equal(32 * 1024, resp.Cost.MemoryUsedBytes);
    }
}
