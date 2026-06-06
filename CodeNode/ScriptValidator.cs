using Acornima;
using Acornima.Ast;

namespace CodeNode;

public class ScriptValidationException(string message) : Exception(message);

// Validação AST do código do usuário. Bloqueia apenas constructs sintáticos que
// não têm equivalente runtime (não dá pra "overridar" via SetValue como fazemos
// com eval/Function): `import` statement e `import()` expression.
//
// O resto da sandbox (eval, fetch, etc.) é feito injetando overrides que jogam
// erros, em JsExecutor.BuildEngine. Length/empty check fica no JsExecutor.
public static class ScriptValidator
{
    public static void ValidateAst(string code)
    {
        Script ast;
        try
        {
            var parser = new Parser(new ParserOptions { EcmaVersion = EcmaVersion.Latest });
            ast = parser.ParseScript(code);
        }
        catch (ParseErrorException ex)
        {
            throw new ScriptValidationException($"Syntax error: {ex.Error.Description}");
        }

        ValidateNode(ast);
    }

    private static void ValidateNode(Node node)
    {
        switch (node.Type)
        {
            case NodeType.ImportDeclaration:
                throw new ScriptValidationException("import declarations are not allowed");
            case NodeType.ImportExpression:
                throw new ScriptValidationException("Dynamic import() is not allowed");
        }

        foreach (var child in node.ChildNodes)
            ValidateNode(child);
    }
}
