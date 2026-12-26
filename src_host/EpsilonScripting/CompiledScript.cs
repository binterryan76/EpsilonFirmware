using EpsilonCore.Commands;
using EpsilonCore.Scripting;
using GenericHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace EpsilonScripting;

/// <summary>
/// A script compiled by a <see cref="ScriptRunner"/>. Compiling happens once, the first time <see cref="Compile"/> or
/// a run needs it, and running it again reuses the compiled code.
/// </summary>
public sealed class CompiledScript : ICompiledScript
{
    private readonly Lazy<Result<ScriptRunner<object>>> compiled;

    /// <summary>
    /// Prepares a script; it is compiled on first use.
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <param name="options">The compile options.</param>
    internal CompiledScript(ScriptDefinition definition, ScriptOptions options)
    {
        Definition = definition;
        Script<object> script = CSharpScript.Create(definition.Code, options, typeof(ScriptGlobals));
        compiled = new(() => CompileNow(definition, script), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Prepares a script with the same code as one already prepared, sharing its compiled code.
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <param name="sameCode">The script with the same code.</param>
    internal CompiledScript(ScriptDefinition definition, CompiledScript sameCode)
    {
        Definition = definition;
        compiled = sameCode.compiled;
    }

    /// <inheritdoc />
    public ScriptDefinition Definition { get; }

    /// <summary>
    /// Compiles the script if it hasn't been, and returns the code to run it.
    /// </summary>
    /// <returns>The compiled script, or its compile errors with their lines.</returns>
    public Result<ScriptRunner<object>> Compile() => compiled.Value;

    /// <summary>
    /// Compiles a script.
    /// </summary>
    /// <param name="definition">The script, for error messages.</param>
    /// <param name="script">The Roslyn script.</param>
    /// <returns>The code to run it, or its compile errors.</returns>
    private static Result<ScriptRunner<object>> CompileNow(ScriptDefinition definition, Script<object> script)
    {
        List<string> errors = [.. script.Compile()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => Describe(definition, diagnostic))];
        if (errors.Count > 0)
            return new Result<ScriptRunner<object>>(new InvalidOperationException(
                $"Script '{definition.Name}' didn't compile:\n\t{string.Join("\n\t", errors)}"));
        return new Result<ScriptRunner<object>>(script.CreateDelegate());
    }

    /// <summary>
    /// Describes a compile error with the line it is on.
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <param name="diagnostic">The error.</param>
    /// <returns>Such as "line 3 of `Home.cs`: error CS0103: The name 'x' does not exist in the current context".</returns>
    internal static string Describe(ScriptDefinition definition, Diagnostic diagnostic)
    {
        uint? line = diagnostic.Location.IsInSource
            ? (uint)diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1
            : null;
        CommandSource where = CommandSource.Script(definition.Path ?? definition.Name, line);
        return $"{where}: {diagnostic.Id}: {diagnostic.GetMessage()}";
    }
}
