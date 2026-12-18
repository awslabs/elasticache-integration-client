// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.Tracing;
using System.Text;
using System.Text.Json;

namespace Amazon.ElastiCache.Integrations.Tests;

public sealed class RoutingPredicatesTests
{
    private const string Allowlist = """
        {
          "predicates": [
            {
              "expr": "service == 'dynamodb' && operation in ops && has(body.TableName) && body.TableName in allowed",
              "vars": {"ops": ["GetItem", "PutItem"], "allowed": ["Users", "Sessions"]}
            },
            {
              "expr": "operation in ops && has(body.RequestItems) && size(body.RequestItems) > 0 && body.RequestItems.all(t, t in allowed)",
              "vars": {"ops": ["BatchGetItem", "BatchWriteItem"], "allowed": ["Users", "Sessions"]}
            },
            {
              "expr": "operation in ops && has(body.TransactItems) && size(body.TransactItems) > 0 && body.TransactItems.all(i, i.all(k, 'TableName' in i[k] && i[k].TableName in allowed))",
              "vars": {"ops": ["TransactGetItems", "TransactWriteItems"], "allowed": ["Users", "Sessions"]}
            }
          ]
        }
        """;

    [Theory]
    [InlineData("GetItem", """{"TableName":"Users"}""", true)]
    [InlineData("PutItem", """{"TableName":"Orders"}""", false)]
    [InlineData("GetItem", """{"TableName":null}""", false)]
    [InlineData("BatchGetItem", """{"RequestItems":{"Users":{},"Sessions":{}}}""", true)]
    [InlineData("BatchWriteItem", """{"RequestItems":{"Users":[],"Orders":[]}}""", false)]
    [InlineData("BatchGetItem", """{"RequestItems":{}}""", false)]
    [InlineData("TransactGetItems", """{"TransactItems":[{"Get":{"TableName":"Users"}},{"Get":{"TableName":"Sessions"}}]}""", true)]
    [InlineData("TransactWriteItems", """{"TransactItems":[{"Put":{"TableName":"Orders"}}]}""", false)]
    [InlineData("TransactGetItems", """{"TransactItems":[{"Get":{"Key":{}}}]}""", false)]
    public void EvaluatesServerAllowlistShapes(string operation, string body, bool expected)
    {
        Assert.Equal(expected, new RoutingPredicates().Matches(Config(Allowlist), Request(operation, body)));
    }

    [Theory]
    [InlineData("{}", "{}", false)]
    [InlineData("""{"predicates":[]}""", "{}", false)]
    [InlineData("""{"predicates":[{"expr":"'true'"}]}""", "{}", false)]
    [InlineData("""{"predicates":[{"expr":"true"}]}""", "[]", false)]
    [InlineData("""{"predicates":[{"expr":"true"}]}""", "{", false)]
    [InlineData("""{"predicates":[{"expr":"body.missing == 'a'"},{"expr":"headers['x-amz-target'] == 'target'"}]}""", "{}", true)]
    public void HandlesMissingPoliciesAndEvaluationErrors(string config, string body, bool expected)
    {
        Assert.Equal(expected, new RoutingPredicates().Matches(Config(config), Request("GetItem", body)));
    }

    [Theory]
    [InlineData("service == 'dynamodb' && operation == 'GetItem' && method == 'POST' && url.startsWith('https://dynamodb.') && headers['x-amz-target'] == 'target' && body.TableName == allowedTable", true)]
    [InlineData("operation == 'PutItem' || body.TableName == 'Orders'", false)]
    public void RequestFieldsTakePrecedenceOverPolicyVariables(string expression, bool expected)
    {
        var config = Config($$"""
            {
              "predicates": [{
                "expr": "{{expression}}",
                "vars": {
                  "service": "other", "operation": "PutItem", "method": "GET", "url": "other",
                  "headers": {"x-amz-target": "other"}, "body": {"TableName": "Orders"},
                  "allowedTable": "Users"
                }
              }]
            }
            """);

        using var listener = new CacheEventListener(4);
        var predicates = new RoutingPredicates();
        var request = Request("GetItem", """{"TableName":"Users"}""");
        Assert.Equal(expected, predicates.Matches(config, request));
        Assert.Equal(expected, predicates.Matches(config, request));
        var warned = new List<string>();
        while (listener.Events.Reader.TryRead(out var diagnostic))
        {
            Assert.Equal(nameof(CacheEventSource.ReservedPredicateVariable), diagnostic.EventName);
            Assert.Equal(EventLevel.Warning, diagnostic.Level);
            Assert.Equal("Ignoring predicate variable '{0}': reserved context name", diagnostic.Message);
            warned.Add(Assert.IsType<string>(Assert.Single(diagnostic.Payload!)));
        }

        Assert.Equal(new[] { "body", "headers", "method", "operation", "service", "url" }, warned.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""{"predicates":[{"expr":"type(operation)"}]}""", false)]
    [InlineData("""{"predicates":[{"expr":"type(operation)"},{"expr":"operation == 'GetItem'"}]}""", true)]
    public void TreatsCelResultConversionExceptionsAsNonMatches(string config, bool expected)
    {
        // Cel.NET's type value throws NotSupportedException when converted to IVal.
        Assert.Equal(expected, new RoutingPredicates().Matches(Config(config), Request("GetItem", "{}")));
    }

    [Theory]
    [InlineData("""{"predicates":null}""")]
    [InlineData("""{"predicates":{}}""")]
    [InlineData("""{"predicates":[1]}""")]
    [InlineData("""{"predicates":[{}]}""")]
    [InlineData("""{"predicates":[{"expr":1}]}""")]
    [InlineData("""{"predicates":[{"expr":" " }]}""")]
    [InlineData("""{"predicates":[{"expr":"(( " }]}""")]
    public void InvalidPoliciesFailValidation(string config)
    {
        Assert.Throws<ElastiCacheIntegrationsConfigUnevaluableException>(() => new RoutingPredicates().Validate(Config(config)));
    }

    private static ResolvedConfig Config(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new ResolvedConfig(TimeSpan.FromMinutes(1), document.RootElement);
    }

    private static ElastiCacheIntegrationsRequest Request(string operation, string body) => new(
        "POST", "https://dynamodb.us-east-1.amazonaws.com/", new Dictionary<string, string> { ["x-amz-target"] = "target" },
        Encoding.UTF8.GetBytes(body), "dynamodb", operation);
}
