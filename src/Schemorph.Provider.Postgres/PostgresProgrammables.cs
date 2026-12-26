using Google.Protobuf;
using Google.Protobuf.Reflection;
using PgSqlParser;
using Schemorph.Core.Planning;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.Postgres;

/// <summary>
/// Idempotent re-definition analysis for programmable objects (ADR-0002
/// strategy 2, P3): views, functions, procedures and triggers. PostgreSQL
/// gives all four kinds a native <c>CREATE OR REPLACE</c> / <c>CREATE OR
/// REPLACE TRIGGER</c> form, so — unlike the SQL Server provider, which
/// rewrites text with a regex because T-SQL's idempotent form is the
/// differently-spelled <c>CREATE OR ALTER</c> — the redefinition script here
/// is built by setting one AST flag and deparsing (the same
/// parse-tree-not-text discipline <see cref="Shadow.SchemaRewriter"/> already
/// uses), never by pattern-matching the keyword.
///
/// Single-schema scope (ADR-0007): object identity is the bare name, the same
/// convention <see cref="PostgresTable.Name"/> already uses for tables — this slice
/// does not qualify by schema, and a reference schema-qualified to something
/// else is read by its bare name too (cross-schema DDL is explicitly a later
/// slice, per <see cref="Shadow.SchemaRewriter"/>'s own boundary).
/// </summary>
internal static class PostgresProgrammables
{
    /// <summary>
    /// <c>CREATE OR REPLACE VIEW</c> only ever appends — PostgreSQL raises
    /// <c>42P16</c> the moment an existing output column is renamed,
    /// reordered, or retyped. This blanket warning is the classification a
    /// view starts with; <see cref="ViewRedefinePlanner"/> then replaces it
    /// with what it actually found against the live database — provably safe
    /// (an append-only change, or a view that does not exist live yet and is
    /// therefore a plain CREATE), a DROP+CREATE plan, or a refusal.
    /// </summary>
    internal const string ViewRedefineRiskNote =
        "PostgreSQL's CREATE OR REPLACE VIEW can only append output columns — " +
        "renaming, reordering, or retyping an existing one is rejected at apply " +
        "time (SQLSTATE 42P16) even though this plan reports the statement itself. " +
        "Review the view's column list if it changed anywhere but the end.";

    public static ProgrammableAnalysis Analyze(IReadOnlyList<PostgresDesiredState.ProgrammableFile> files)
    {
        var messages = new List<RawMessage>();
        var parsedObjects = new List<(string ObjectName, string ObjectType, string Path, string Text,
            string ApplyScript, IReadOnlyList<string> Referenced, List<string> Called)>();

        foreach (var file in files)
        {
            // Load already parsed this file to classify it; re-parsing here
            // keeps PostgresDesiredState a pure classifier and this the only place
            // that owns the AST rewrite, at the cost of one cheap re-parse of
            // a single-statement file.
            var parsed = Parser.Parse(file.Text);
            if (parsed.Error is not null || parsed.Value is null || parsed.Value.Stmts.Count != 1)
            {
                messages.Add(new RawMessage("Error", "SCHEMORPH003",
                    $"{file.Path}: failed to re-parse a file already classified as a single " +
                    "programmable statement — this is an internal inconsistency, please report it."));
                continue;
            }

            var stmt = parsed.Value.Stmts[0].Stmt;
            var described = Describe(stmt);
            if (described is null)
            {
                messages.Add(new RawMessage("Error", "SCHEMORPH003",
                    $"{file.Path}: not a recognized programmable statement."));
                continue;
            }

            var (name, objectType, setReplace, selfReference) = described.Value;
            setReplace();

            var deparsed = Parser.Deparse(parsed.Value);
            if (deparsed.Error is not null || deparsed.Value is null)
            {
                messages.Add(new RawMessage("Error", "SCHEMORPH003",
                    $"{file.Path}: failed to render an idempotent redefinition " +
                    $"({deparsed.Error?.Message})."));
                continue;
            }

            var referenced = CollectRangeVarNames(stmt)
                .Where(n => n != selfReference)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var script = stmt.CreateTrigStmt is { Isconstraint: true } constraintTrigger
                ? DropBefore(constraintTrigger) + deparsed.Value
                : deparsed.Value;
            parsedObjects.Add((name, objectType, file.Path, file.Text, script, referenced,
                CollectCalledNames(stmt).Distinct(StringComparer.Ordinal).ToList()));
        }

        // A name several routine files declare is several overloads: each file's object is then named by its
        // argument types too, so the ledger and the plan tell them apart. A name declared once keeps its bare name.
        var overloaded = parsedObjects.Where(o => IsRoutine(o.ObjectType))
            .GroupBy(o => o.ObjectName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < parsedObjects.Count; i++)
        {
            var o = parsedObjects[i];
            if (!IsRoutine(o.ObjectType) || !overloaded.Contains(o.ObjectName)) continue;
            if (SignatureLabel(o.Text) is { } label)
            {
                parsedObjects[i] = o with { ObjectName = $"{o.ObjectName}({label})" };
            }
            else
            {
                messages.Add(new RawMessage("Error", "SCHEMORPH004",
                    $"{o.Path}: {o.ObjectName} is declared by more than one file, so each file has to name its argument " +
                    "types — a type written as table.column%TYPE cannot be told apart from the other overloads before apply."));
            }
        }

        foreach (var duplicate in parsedObjects.GroupBy(o => o.ObjectName, StringComparer.Ordinal)
                     .Where(g => g.Count() > 1))
        {
            messages.Add(new RawMessage("Error", "SCHEMORPH004",
                $"{duplicate.Key} is defined in more than one file: " +
                string.Join(", ", duplicate.Select(o => o.Path).OrderBy(p => p, StringComparer.Ordinal)) + "."));
        }
        if (messages.Any(m => m.Severity == "Error"))
        {
            return new ProgrammableAnalysis(Array.Empty<ProgrammableObjectInfo>(), messages);
        }

        var names = parsedObjects.Select(o => o.ObjectName).ToHashSet(StringComparer.Ordinal);
        var routinesByName = parsedObjects.Where(o => IsRoutine(o.ObjectType))
            .GroupBy(o => RoutineName(o.Text) ?? o.ObjectName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(o => o.ObjectName).ToList(), StringComparer.Ordinal);
        var dependencies = WithCalls(
            parsedObjects.Select(o => (o.ObjectName, (IReadOnlyList<string>)o.Referenced, (IReadOnlyList<string>)o.Called)).ToList(), routinesByName);
        var objects = parsedObjects.Select(o => new ProgrammableObjectInfo(
            o.ObjectName, o.ObjectType, o.Path, o.Text, o.ApplyScript,
            DependsOn: dependencies[o.ObjectName].Where(names.Contains)
                .OrderBy(n => n, StringComparer.Ordinal).ToList(),
            DependsOnTables: o.Referenced.Where(n => !names.Contains(n))
                .OrderBy(n => n, StringComparer.Ordinal).ToList(),
            RiskOverride: o.ObjectType == "View" ? RiskLevel.Warning : null,
            RiskNote: o.ObjectType == "View" ? ViewRedefineRiskNote : null))
            .ToList();

        return new ProgrammableAnalysis(objects, messages);
    }

    /// <summary>
    /// This statement's bare object name, Schemorph object-type label (from
    /// <see cref="Schemorph.Core.Planning.ProgrammableObjects.ObjectTypes"/> —
    /// the vocabulary the redefine runner and plan builder already key on), the
    /// AST mutation that turns it idempotent, and the name to exclude from its
    /// own referenced-names walk (a view's <c>ViewStmt.View</c> would otherwise
    /// count as a reference to itself; a trigger's own table is a real
    /// dependency and is deliberately not excluded here).
    /// </summary>
    private static (string Name, string ObjectType, Action SetReplace, string? SelfReference)? Describe(Node stmt)
    {
        if (stmt.ViewStmt is { } view)
        {
            return (view.View.Relname, "View", () => view.Replace = true, view.View.Relname);
        }

        if (stmt.CreateFunctionStmt is { } func)
        {
            var name = LastPart(func.Funcname);
            if (name is null) return null;
            var kind = func.IsProcedure ? "Procedure"
                : func.ReturnType is { Setof: true } ? "TableValuedFunction"
                : "ScalarFunction";
            return (name, kind, () => func.Replace = true, null);
        }

        if (stmt.CreateTrigStmt is { } trig)
        {
            return ($"{trig.Relation.Relname}.{trig.Trigname}", "DmlTrigger", () => trig.Replace = !trig.Isconstraint, null);
        }

        return null;
    }

    /// <summary>
    /// The engine has no <c>OR REPLACE</c> for a constraint trigger, so its idempotent form is a drop and a create. Nothing
    /// can depend on a trigger, and both run in the apply's one transaction.
    /// </summary>
    private static string DropBefore(CreateTrigStmt trigger)
    {
        var table = DesiredStateRenderer.Quote(trigger.Relation.Relname);
        if (trigger.Relation.Schemaname.Length > 0) table = $"{DesiredStateRenderer.Quote(trigger.Relation.Schemaname)}.{table}";
        return $"DROP TRIGGER IF EXISTS {DesiredStateRenderer.Quote(trigger.Trigname)} ON {table};\n";
    }

    /// <summary>
    /// The argument types a routine file's identity is made of — what the engine's
    /// <c>pg_get_function_identity_arguments</c> counts: IN, INOUT and VARIADIC parameters, and a procedure's
    /// OUT parameters too — each as a type name the engine resolves with <c>to_regtype</c>.
    /// Null when the file is not a routine, or when a type cannot be named before the routine
    /// exists (<c>%TYPE</c>, which the engine resolves only at creation).
    /// </summary>
    /// <remarks>
    /// The parser has already normalized spelling (<c>int</c> and <c>integer</c> are both
    /// <c>pg_catalog.int4</c>); what it cannot know — which schema an unqualified name means —
    /// is the engine's to answer, so no alias table lives here. A type modifier
    /// (<c>varchar(10)</c>) is not part of a routine's identity and is not rendered.
    /// </remarks>
    public static IReadOnlyList<string>? SignatureTypes(string text)
    {
        var parsed = Parser.Parse(text);
        if (parsed.Error is not null || parsed.Value is null || parsed.Value.Stmts.Count != 1) return null;
        if (parsed.Value.Stmts[0].Stmt.CreateFunctionStmt is not { } func) return null;

        var types = new List<string>();
        foreach (var node in func.Parameters)
        {
            if (node.FunctionParameter is not { } parameter) return null;
            var counts = parameter.Mode switch
            {
                FunctionParameterMode.FuncParamIn or FunctionParameterMode.FuncParamInout
                    or FunctionParameterMode.FuncParamVariadic or FunctionParameterMode.FuncParamDefault => true,
                FunctionParameterMode.FuncParamOut => func.IsProcedure,
                _ => false,   // TABLE columns are results, not arguments
            };
            if (!counts) continue;

            var type = parameter.ArgType;
            if (type is null || type.PctType || type.Names.Count == 0) return null;
            var parts = type.Names.Select(n => n.String?.Sval).ToList();
            if (parts.Any(p => p is null)) return null;
            types.Add(string.Join(".", parts.Select(p => DesiredStateRenderer.Quote(p!)))
                      + (type.ArrayBounds.Count > 0 ? "[]" : ""));
        }
        return types;
    }

    internal static bool IsRoutine(string objectType) => objectType is "ScalarFunction" or "TableValuedFunction" or "Procedure";

    /// <summary>
    /// A declared routine: its object name (the bare name, or <c>name(types)</c> when several files declare the
    /// name), the bare name the catalog knows it by, and its <see cref="SignatureTypes"/>.
    /// </summary>
    internal sealed record DeclaredRoutine(string ObjectName, string Name, IReadOnlyList<string>? Types);

    /// <summary>The routines among <paramref name="objects"/>, each as <see cref="DeclaredRoutine"/>.</summary>
    internal static IReadOnlyList<DeclaredRoutine> DeclaredRoutinesOf(IEnumerable<ProgrammableObjectInfo> objects)
        => objects.Where(o => IsRoutine(o.ObjectType))
            .Select(o => new DeclaredRoutine(o.ObjectName, RoutineName(o.FileText) ?? o.ObjectName, SignatureTypes(o.FileText)))
            .ToList();

    private static string? RoutineName(string text)
    {
        var parsed = Parser.Parse(text);
        return parsed.Value is { Stmts.Count: 1 } value && value.Stmts[0].Stmt.CreateFunctionStmt is { } func
            ? LastPart(func.Funcname)
            : null;
    }

    /// <summary>
    /// The argument types as an overloaded routine's object name carries them — <c>int4, text[]</c>: the
    /// parser's normal spelling (so <c>int</c> and <c>integer</c> are the same label), without the
    /// <c>pg_catalog</c> qualifier. Null when <see cref="SignatureTypes"/> is.
    /// </summary>
    private static string? SignatureLabel(string text)
    {
        var parsed = Parser.Parse(text);
        if (parsed.Value is not { Stmts.Count: 1 } value || value.Stmts[0].Stmt.CreateFunctionStmt is not { } func) return null;
        if (SignatureTypes(text) is null) return null;

        var labels = new List<string>();
        foreach (var node in func.Parameters)
        {
            var parameter = node.FunctionParameter!;
            var counts = parameter.Mode switch
            {
                FunctionParameterMode.FuncParamIn or FunctionParameterMode.FuncParamInout
                    or FunctionParameterMode.FuncParamVariadic or FunctionParameterMode.FuncParamDefault => true,
                FunctionParameterMode.FuncParamOut => func.IsProcedure,
                _ => false,
            };
            if (!counts) continue;
            var parts = parameter.ArgType.Names.Select(n => n.String.Sval).SkipWhile(p => p == "pg_catalog");
            labels.Add(string.Join(".", parts) + (parameter.ArgType.ArrayBounds.Count > 0 ? "[]" : ""));
        }
        return string.Join(", ", labels);
    }

    /// <summary>
    /// The bare name from a possibly schema-qualified identifier list
    /// (<c>CreateFunctionStmt.Funcname</c>) — its last element, mirroring the
    /// single-schema, bare-name convention this whole analysis uses.
    /// </summary>
    private static string? LastPart(Google.Protobuf.Collections.RepeatedField<Node> parts) =>
        parts.Count == 0 ? null : parts[^1].String?.Sval;

    /// <summary>
    /// Every table/view name this statement's tree references, walked
    /// generically over the protobuf AST (the same reflection-driven walk
    /// <see cref="Shadow.SchemaRewriter"/> uses to rewrite schema
    /// qualifiers) — so coverage does not depend on enumerating expression
    /// node types. A function or procedure's body is picked up only when the
    /// SQL-standard <c>BEGIN ATOMIC … END</c> form parses it into real AST
    /// (<c>CreateFunctionStmt.SqlBody</c>); a <c>LANGUAGE plpgsql AS $$…$$</c>
    /// body is an opaque string literal to this grammar and contributes
    /// nothing — best-effort dependency tracking, not exhaustive, and never
    /// gating: a missed dependency costs a stale cached definition until the
    /// object's own file next changes, not an incorrect apply.
    /// </summary>
    private static IEnumerable<string> CollectRangeVarNames(IMessage message)
        => Walk(message).OfType<RangeVar>().Select(r => r.Relname).Where(n => !string.IsNullOrEmpty(n));

    /// <summary>
    /// The bare name of every routine this statement calls where the engine resolves it: creating a view, a trigger or a
    /// <c>BEGIN ATOMIC</c> body fails when the routine is not there yet.
    /// </summary>
    private static IEnumerable<string> CollectCalledNames(IMessage message)
        => Walk(message)
            .Select(m => m switch
            {
                FuncCall call => LastPart(call.Funcname),
                CreateTrigStmt trigger => LastPart(trigger.Funcname),
                _ => null,
            })
            .OfType<string>();

    private static IEnumerable<IMessage> Walk(IMessage message)
    {
        yield return message;
        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            if (field.FieldType != FieldType.Message) continue;
            var value = field.Accessor.GetValue(message);
            var children = field.IsRepeated
                ? ((System.Collections.IEnumerable)value).OfType<IMessage>()
                : value is IMessage child ? [child] : [];
            foreach (var below in children.SelectMany(Walk)) yield return below;
        }
    }

    /// <summary>
    /// The routines each object calls, added to what it reads. A call names a routine without its argument types, so it
    /// points at every overload; an edge that would close a circle is such an overload the object does not call (the
    /// engine could not have created the circle either) and is left out.
    /// </summary>
    private static Dictionary<string, HashSet<string>> WithCalls(
        IReadOnlyList<(string Name, IReadOnlyList<string> Reads, IReadOnlyList<string> Calls)> objects,
        IReadOnlyDictionary<string, List<string>> routinesByName)
    {
        var edges = objects.ToDictionary(o => o.Name, o => o.Reads.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

        bool Reaches(string from, string to, HashSet<string> seen)
            => from == to || seen.Add(from) && edges[from].Any(next => edges.ContainsKey(next) && Reaches(next, to, seen));

        foreach (var (name, _, calls) in objects)
            foreach (var routine in calls.SelectMany(c => routinesByName.GetValueOrDefault(c) ?? []))
                if (!Reaches(routine, name, [])) edges[name].Add(routine);
        return edges;
    }
}
