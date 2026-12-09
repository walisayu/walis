using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Walis.Core.Jenkins;

namespace Walis.Tests;

public class GroovySafetyTests
{
    internal static string Nested(string shape, int depth)
    {
        static string Repeat(string value, int count) => string.Concat(Enumerable.Repeat(value, count));
        return shape switch
        {
            "parentheses" => "x = " + new string('(', depth) + "1" + new string(')', depth),
            "unterminated" => "x = " + new string('(', depth),
            "calls" => "x = " + Repeat("f(", depth) + "1" + new string(')', depth),
            "method-chain" => "x = " + Repeat("f(", depth) + "1" + new string(')', depth) + ".trim()",
            "lists" => "x = " + new string('[', depth) + "1" + new string(']', depth),
            "maps" => "x = " + Repeat("[a:", depth) + "1" + new string(']', depth),
            "indexers" => "x = " + Repeat("a[", depth) + "1" + new string(']', depth),
            "closures" => Repeat("node { ", depth) + "echo 'ok'" + Repeat(" }", depth),
            "mixed" => Repeat("node { x = [f(", depth) + "1" + Repeat(")] }", depth),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    [Theory]
    [InlineData("parentheses")]
    [InlineData("unterminated")]
    [InlineData("calls")]
    [InlineData("method-chain")]
    [InlineData("lists")]
    [InlineData("maps")]
    [InlineData("indexers")]
    [InlineData("closures")]
    [InlineData("mixed")]
    public void DeepInputIsRejectedBeforeStackExhaustion(string shape)
    {
        var source = Nested(shape, 4096);
        Assert.True(source.Length < JenkinsImporter.MaximumLength);
        Assert.Throws<GroovyParseLimitException>(() => GroovyParser.Parse(source));
        Assert.Throws<GroovyParseLimitException>(() => JenkinsImporter.Import(source, "deep"));
    }

    [Theory]
    [InlineData("parentheses")]
    [InlineData("calls")]
    [InlineData("lists")]
    [InlineData("maps")]
    [InlineData("indexers")]
    [InlineData("closures")]
    [InlineData("mixed")]
    public void OrdinaryNestedInputStillParses(string shape)
    {
        Assert.NotEmpty(GroovyParser.Parse(Nested(shape, 8)));
    }

    [Fact]
    public void WideInputAndQuotedDelimitersDoNotConsumeTheRecursionBudget()
    {
        var quoted = new string('(', 10000);
        var source = "// " + quoted + "\n/* " + quoted + " */\n" +
                     string.Concat(Enumerable.Repeat("echo 'ok'\n", 1000)) + "echo '" + quoted + "'";
        var nodes = GroovyParser.Parse(source);
        Assert.Equal(1001, nodes.Count);
        Assert.Equal(quoted, Assert.IsType<GroovyString>(Assert.IsType<GroovyCall>(nodes[^1]).First).Text);
    }
}

public class GroovyImportSafetyApiTests(WalisApiFactory factory) : IClassFixture<WalisApiFactory>
{
    [Theory]
    [InlineData("parentheses", false)]
    [InlineData("closures", false)]
    [InlineData("maps", false)]
    [InlineData("parentheses", true)]
    [InlineData("closures", true)]
    [InlineData("maps", true)]
    public async Task RejectsDeepImportsAndContinuesServingRequests(string shape, bool embedded)
    {
        var client = factory.CreateClient();
        var source = GroovySafetyTests.Nested(shape, 4096);
        var content = embedded
            ? "<flow-definition><definition><script><![CDATA[" + source + "]]></script></definition></flow-definition>"
            : source;
        var rejected = await client.PostAsJsonAsync("/api/jobs/import/jenkins", new { content, name = "deep" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("巢狀結構過深", problem.GetProperty("errors").GetProperty("content")[0].GetString());

        var healthy = await client.PostAsJsonAsync("/api/jobs/import/jenkins",
            new { content = "node { stage('Build') { sh 'echo ok' } }", name = "normal" });
        Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
        var result = await healthy.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEmpty(result.GetProperty("job").GetProperty("actions").EnumerateArray());
    }
}
