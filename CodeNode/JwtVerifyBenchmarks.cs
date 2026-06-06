#if !AOT_BUILD
using System.Security.Cryptography;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;

namespace CodeNode;

// Microbench da operação que o LB faz por request: verify de JWT.
// HS256 = HMAC-SHA256 (simétrico). RS256 = RSA-PKCS1-v1_5 + SHA256 (2048-bit).
//
// Mede só o cripto — exclui parse de claims, b64url decode, etc., que são
// O(strlen) e iguais nos dois. O delta entre os dois aqui é exatamente o que
// pesa por request no nginx LB sob ataque (signature verify é o gargalo do
// caminho rejected).
//
// Rodar (host, fora do Docker):
//   dotnet run -c Release --project CodeNode -- --bench --filter "*JwtVerify*"
[BenchmarkCategory("JwtVerify")]
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByCategory)]
public class JwtVerifyBenchmarks
{
    private byte[]    _hmacKey       = null!;
    private byte[]    _signingInput  = null!;
    private byte[]    _hmacSignature = null!;
    private RSA       _rsa           = null!;
    private byte[]    _rsaSignature  = null!;

    [GlobalSetup]
    public void Setup()
    {
        _hmacKey      = Encoding.UTF8.GetBytes("dev-secret-trocar-em-prd-nao-usar-essa-string-de-32-bytes-no-prd");
        // Signing input típico de um JWT (header + "." + payload base64url):
        // header ~30 chars, payload ~150 chars depois de b64.
        _signingInput = Encoding.UTF8.GetBytes(
            "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9." +
            "eyJpc3MiOiJmYWFzIiwiYXVkIjoiZmFhcy1hcGkiLCJ0ZW5hbnRJZCI6InRlbmFudC1hIiwiaWF0IjoxNzMwMDAwMDAwLCJleHAiOjE3MzAwMDM2MDB9");

        // HMAC: gera 1 vez a signature pra reutilizar em todas as iterações.
        using (var hmac = new HMACSHA256(_hmacKey))
            _hmacSignature = hmac.ComputeHash(_signingInput);

        // RSA 2048 — mesmo tamanho que dev keypair em infra/jwt/jwt-public-dev.pem.
        _rsa = RSA.Create(2048);
        _rsaSignature = _rsa.SignData(
            _signingInput,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
    }

    [GlobalCleanup]
    public void Cleanup() => _rsa.Dispose();

    [Benchmark(Baseline = true, Description = "HS256 verify (HMAC-SHA256)")]
    public bool Hs256Verify()
    {
        using var hmac = new HMACSHA256(_hmacKey);
        var computed = hmac.ComputeHash(_signingInput);
        return CryptographicOperations.FixedTimeEquals(computed, _hmacSignature);
    }

    [Benchmark(Description = "RS256 verify (RSA-2048, PKCS1-v1_5, SHA-256)")]
    public bool Rs256Verify() => _rsa.VerifyData(
        _signingInput,
        _rsaSignature,
        HashAlgorithmName.SHA256,
        RSASignaturePadding.Pkcs1);
}
#endif
