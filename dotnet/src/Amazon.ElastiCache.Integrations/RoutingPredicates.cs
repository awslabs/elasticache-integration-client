// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Cel.Checker;
using Cel.Common.Types;
using Cel.Common.Types.Ref;
using Cel.Tools;

namespace Amazon.ElastiCache.Integrations;

/// <summary>Compiles the CEL policy once per resolved config, before the runtime publishes it.</summary>
internal sealed class RoutingPredicates
{
    private readonly ConditionalWeakTable<ResolvedConfig, Predicate[]> _programs = new();

    public void Validate(ResolvedConfig config) => _ = _programs.GetValue(config, Compile);

    public bool Matches(ResolvedConfig config, ElastiCacheIntegrationsRequest request)
    {
        var predicates = _programs.GetValue(config, Compile);
        if (predicates.Length == 0)
        {
            return false;
        }

        object body = new Dictionary<string, object>();
        if (!request.Body.IsEmpty)
        {
            try
            {
                _ = RespEncoder.StrictUtf8.GetCharCount(request.Body.Span);
                using var document = JsonDocument.Parse(request.Body);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                body = ToCelValue(document.RootElement);
            }
            catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException)
            {
                return false;
            }
        }

        var arguments = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["service"] = request.Metadata.Service,
            ["operation"] = request.Metadata.Operation,
            ["method"] = request.Method,
            ["url"] = request.Url,
            ["headers"] = request.Headers,
            ["body"] = body,
        };
        return predicates.Any(predicate => predicate.Matches(arguments));
    }

    private static Predicate[] Compile(ResolvedConfig config)
    {
        if (!config.Raw.TryGetProperty("predicates", out var entries))
        {
            return [];
        }

        if (entries.ValueKind != JsonValueKind.Array)
        {
            throw new ElastiCacheIntegrationsConfigUnevaluableException("The cache config predicates must be an array.");
        }

        var host = ScriptHost.NewBuilder().Build();
        return [.. entries.EnumerateArray().Select(entry => CompilePredicate(host, entry))];
    }

    private static Predicate CompilePredicate(ScriptHost host, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("expr", out var expression)
            || expression.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(expression.GetString()))
        {
            throw new ElastiCacheIntegrationsConfigUnevaluableException("A cache config predicate must have a nonempty string expression.");
        }

        var types = new Dictionary<string, Google.Api.Expr.V1Alpha1.Type>(StringComparer.Ordinal)
        {
            ["service"] = Decls.String,
            ["operation"] = Decls.String,
            ["method"] = Decls.String,
            ["url"] = Decls.String,
            ["headers"] = Decls.NewMapType(Decls.String, Decls.String),
            ["body"] = Decls.Dyn,
        };
        var variables = new Dictionary<string, object>(StringComparer.Ordinal);
        if (entry.TryGetProperty("vars", out var vars) && vars.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in vars.EnumerateObject())
            {
                if (!types.ContainsKey(property.Name))
                {
                    variables[property.Name] = ToCelValue(property.Value);
                }
                else
                {
                    CacheEventSource.Log.ReservedPredicateVariable(property.Name);
                }
            }
        }

        foreach (var name in variables.Keys)
        {
            types.Add(name, Decls.Dyn);
        }

        try
        {
            var declarations = types.Select(pair => Decls.NewVar(pair.Key, pair.Value)).ToArray();
            return new Predicate(host.BuildScript(expression.GetString()!).WithDeclarations(declarations).Build(), variables);
        }
        catch (Exception e) when (e is ScriptException or ArgumentException)
        {
            throw new ElastiCacheIntegrationsConfigUnevaluableException("A cache config predicate could not be compiled.", e);
        }
    }

    private static object ToCelValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => ToMap(value),
        JsonValueKind.Array => value.EnumerateArray().Select(ToCelValue).ToArray(),
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => NullT.NullValue,
    };

    private static Dictionary<string, object> ToMap(JsonElement value)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            result[property.Name] = ToCelValue(property.Value);
        }

        return result;
    }

    private sealed record Predicate(Script Program, Dictionary<string, object> Variables)
    {
        public bool Matches(Dictionary<string, object> arguments)
        {
            try
            {
                return Program.Execute<IVal>(name => arguments.TryGetValue(name, out var value)
                    ? value
                    : Variables.GetValueOrDefault(name)) is BoolT result && result.BooleanValue();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Cel.NET can throw other exception types during evaluation and result conversion.
                return false;
            }
        }
    }
}
