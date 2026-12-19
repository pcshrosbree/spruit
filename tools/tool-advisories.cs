// Checks the .NET local tools pinned in dotnet tool manifests against the OSV advisory database
// (https://osv.dev). NuGet audit, which runs during restore, does not look at tool manifests. The
// just recipe dotnet-audit runs it; from the repository root:
//
//   dotnet run --file tools/tool-advisories.cs -- [--osv-url URL] MANIFEST...
//
// It sends OSV one batch query for every tool and version in the manifests. It exits 0 when OSV
// knows no advisory for any of them, and 1 when it knows one. It also exits 1 when a manifest
// cannot be read or pins no tools, or when the query fails or its answer is not in the expected
// shape, so that a check that did not run never reads as a pass. A usage error exits 2. --osv-url
// replaces the query's address, so that a test can make it fail.
//
// OSV sees only the tool package's own id and version. A tool package carries its dependencies
// inside it, and this check cannot see those.

#:property TreatWarningsAsErrors=true

using System.Text.Json;

return ToolAdvisories.Run(args);

internal static class ToolAdvisories
{
    private const string Usage = "usage: dotnet run --file tools/tool-advisories.cs -- [--osv-url URL] MANIFEST...";

    private const string OsvQueryBatchUrl = "https://api.osv.dev/v1/querybatch";

    // OSV's answer for a handful of tools is a few kilobytes; a far larger one is refused unread.
    private const int MaxAnswerBytes = 1024 * 1024;

    private sealed record Tool(string Manifest, string Id, string Version);

    public static int Run(string[] args)
    {
        if (!TryParseArgs(args, out Uri url, out List<string> manifests))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            List<Tool> tools = [.. manifests.SelectMany(ReadManifest)];
            List<string>[] advisories = Query(url, tools);
            int found = 0;
            for (int i = 0; i < tools.Count; i++)
            {
                if (advisories[i].Count > 0)
                {
                    found++;
                    Console.WriteLine(
                        $"{tools[i].Manifest}: {tools[i].Id} {tools[i].Version}: {string.Join(", ", advisories[i])}"
                    );
                }
            }
            if (found > 0)
            {
                Console.Error.WriteLine($"error: OSV knows advisories for {found} of {tools.Count} tools");
                return 1;
            }
            Console.WriteLine($"OSV knows no advisory for any of the {tools.Count} tools.");
            return 0;
        }
        // The program's top: any failure, such as an unreadable manifest, a network error or an
        // answer in an unexpected shape, is reported in one line and fails the check.
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    // At least one manifest, and --osv-url at most once, with an absolute http or https address.
    private static bool TryParseArgs(string[] args, out Uri url, out List<string> manifests)
    {
        url = new Uri(OsvQueryBatchUrl);
        manifests = [];
        bool urlGiven = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--osv-url", StringComparison.Ordinal))
            {
                if (
                    urlGiven
                    || i + 1 >= args.Length
                    || !Uri.TryCreate(args[++i], UriKind.Absolute, out Uri? given)
                    || !(
                        string.Equals(given.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
                        || string.Equals(given.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                    )
                )
                {
                    return false;
                }
                url = given;
                urlGiven = true;
            }
            else if (args[i].StartsWith('-'))
            {
                return false;
            }
            else
            {
                manifests.Add(args[i]);
            }
        }
        return manifests.Count > 0;
    }

    // Every tool a manifest pins, from its "tools" object: { "<id>": { "version": "<version>" } }.
    // A manifest that pins no tools fails the check, so that an emptied manifest is not skipped.
    private static List<Tool> ReadManifest(string path)
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(path));
        if (
            !manifest.RootElement.TryGetProperty("tools", out JsonElement tools)
            || tools.ValueKind != JsonValueKind.Object
        )
        {
            throw new InvalidDataException($"The manifest {path} has no \"tools\" object.");
        }
        List<Tool> result = [];
        foreach (JsonProperty tool in tools.EnumerateObject())
        {
            string? version =
                tool.Value.ValueKind == JsonValueKind.Object
                && tool.Value.TryGetProperty("version", out JsonElement v)
                && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(tool.Name) || string.IsNullOrWhiteSpace(version))
            {
                throw new InvalidDataException(
                    $"The manifest {path} has a tool with no id or no version: '{tool.Name}'."
                );
            }
            result.Add(new Tool(path, tool.Name, version));
        }
        if (result.Count == 0)
        {
            throw new InvalidDataException($"The manifest {path} pins no tools.");
        }
        return result;
    }

    // The ids of the advisories OSV knows for each tool, in the order of the tools. OSV matches
    // NuGet package ids without regard to case, as NuGet does.
    private static List<string>[] Query(Uri url, List<Tool> tools)
    {
        using HttpClient client = new() { MaxResponseContentBufferSize = MaxAnswerBytes };
        using ByteArrayContent content = new(QueryBody(tools));
        content.Headers.ContentType = new("application/json");
        using HttpRequestMessage request = new(HttpMethod.Post, url) { Content = content };
        // Send reads the whole answer into a buffer before it returns, within the client's limit.
        using HttpResponseMessage response = client.Send(request);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"OSV answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
        using Stream answerStream = response.Content.ReadAsStream();
        using JsonDocument answer = JsonDocument.Parse(answerStream);

        // One result per query, in the order of the queries.
        if (
            answer.RootElement.ValueKind != JsonValueKind.Object
            || !answer.RootElement.TryGetProperty("results", out JsonElement results)
            || results.ValueKind != JsonValueKind.Array
            || results.GetArrayLength() != tools.Count
        )
        {
            throw new InvalidDataException(
                $"OSV's answer does not hold one result for each of the {tools.Count} tools."
            );
        }
        List<string>[] advisories = new List<string>[tools.Count];
        int index = 0;
        foreach (JsonElement result in results.EnumerateArray())
        {
            advisories[index] = AdvisoryIds(result, tools[index]);
            index++;
        }
        return advisories;
    }

    private static byte[] QueryBody(List<Tool> tools)
    {
        using MemoryStream body = new();
        using (Utf8JsonWriter writer = new(body))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("queries");
            foreach (Tool tool in tools)
            {
                writer.WriteStartObject();
                writer.WriteStartObject("package");
                writer.WriteString("name", tool.Id);
                writer.WriteString("ecosystem", "NuGet");
                writer.WriteEndObject();
                writer.WriteString("version", tool.Version);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return body.ToArray();
    }

    // A result with no advisories is an empty object; otherwise it holds only "vulns", a list of
    // objects with an "id". Anything else, such as an "error" or a "next_page_token" (more
    // advisories than one answer holds), fails the check rather than being read as clean.
    private static List<string> AdvisoryIds(JsonElement result, Tool tool)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"OSV's result for {tool.Id} is not an object.");
        }
        List<string> ids = [];
        foreach (JsonProperty property in result.EnumerateObject())
        {
            if (!string.Equals(property.Name, "vulns", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"OSV's result for {tool.Id} holds an unexpected '{property.Name}'.");
            }
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"OSV's result for {tool.Id} holds 'vulns' that is not a list.");
            }
            foreach (JsonElement vuln in property.Value.EnumerateArray())
            {
                ids.Add(
                    vuln.ValueKind == JsonValueKind.Object
                    && vuln.TryGetProperty("id", out JsonElement id)
                    && id.ValueKind == JsonValueKind.String
                        ? id.GetString() ?? "an advisory without an id"
                        : "an advisory without an id"
                );
            }
        }
        return ids;
    }
}
