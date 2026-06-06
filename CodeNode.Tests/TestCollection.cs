namespace CodeNode.Tests;

// xUnit Collection — uma única FaasAppFactory pra suite inteira (boot do
// container Redis é caro). Tests dentro da collection rodam serialmente.
// Usar stateId único por test pra evitar interferência.
[CollectionDefinition(Name)]
public sealed class FaasCollection : ICollectionFixture<FaasAppFactory>
{
    public const string Name = "FaaS E2E";
}
