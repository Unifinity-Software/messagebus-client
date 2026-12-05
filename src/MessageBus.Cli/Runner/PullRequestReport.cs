using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBus.Contracts.Messaging;

namespace MessageBus.Cli.Runner;

internal sealed record PullRequestReport(string? HowTested = null, string? DocsImpact = null)
{
    private const string Keys = @"how[- ]tested|docs[- ]impact";
    private const RegexOptions KeyOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Heading = new(@"^#{1,6}(?:[ \t]+|$)");
    private static readonly Regex KeyName = new(@"^(?:" + Keys + @")\z", KeyOptions);
    private static readonly Regex ReportHeading = new(
        @"^(?:\*\*(?<key>" + Keys + @")\*\*|(?<key>" + Keys + @"))(?:[ \t]+#+)?$", KeyOptions);
    private static readonly Regex ReportLine = new(
        @"^(?:\*\*(?<key>" + Keys + @"):\*\*|\*\*(?<key>" + Keys + @")\*\*:|(?<key>" + Keys + @"):)", KeyOptions);
    private static readonly Regex KeyLine = new(@"^(?:[a-z][a-z0-9]*(?:-[a-z0-9]+)*:|\*\*[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?::\*\*|\*\*:))");
    private static readonly Regex Fence = new(@"^(`{3,}|~{3,})");

    internal static PullRequestReport Read(MessageBody reply)
    {
        var report = new PullRequestReport();
        if (reply.Data is { ValueKind: JsonValueKind.Object } data)
        {
            if (data.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Object)
                report = ReadObject(report, outputs);
            report = ReadObject(report, data);
        }

        return ReadText(ReadText(report, reply.Details), reply.Summary);
    }

    private static PullRequestReport ReadObject(PullRequestReport report, JsonElement data)
    {
        foreach (var property in data.EnumerateObject())
            if (KeyName.IsMatch(property.Name) && property.Value.ValueKind == JsonValueKind.String)
                report = WithValue(report, property.Name, property.Value.GetString());
        return report;
    }

    private static PullRequestReport ReadText(PullRequestReport report, string? text)
    {
        if (text is null) return report;

        string? fence = null;
        var block = new StringBuilder();
        var lines = new List<(string Text, bool IsFence)>();
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            var marker = Fence.Match(line);
            if (fence is not null)
            {
                block.Append('\n').Append(raw);
                if (marker.Success && marker.Value[0] == fence[0] && marker.Length >= fence.Length
                    && marker.Length == line.Length)
                {
                    lines.Add((block.ToString(), true));
                    fence = null;
                }
            }
            else if (marker.Success)
            {
                fence = marker.Value;
                block.Clear().Append(raw);
            }
            else
            {
                lines.Add((raw.TrimEnd(), false));
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].IsFence) continue;
            var line = lines[i].Text.TrimStart();
            var heading = Heading.Match(line);
            var label = heading.Success ? line[heading.Length..] : line;
            var field = heading.Success ? ReportHeading.Match(label) : ReportLine.Match(label);
            if (!field.Success) continue;

            var key = field.Groups["key"].Value;
            var value = new StringBuilder(heading.Success ? "" : line[field.Length..].Trim());
            if (heading.Success || IsHowTested(key))
            {
                while (i + 1 < lines.Count)
                {
                    var (raw, isFence) = lines[i + 1];
                    var next = raw.TrimStart();
                    if (next.Length == 0 && heading.Success && value.Length == 0)
                    {
                        i++;
                        continue;
                    }
                    if (isFence)
                    {
                        if (heading.Success && value.Length == 0)
                        {
                            value.Append(raw);
                            i++;
                        }
                        break;
                    }
                    if (Heading.IsMatch(next)
                        || KeyLine.IsMatch(next) || ReportLine.IsMatch(next)
                        || next.Length == 0)
                        break;
                    if (value.Length > 0) value.Append('\n');
                    value.Append(raw);
                    i++;
                }
            }
            report = WithValue(report, key, value.ToString());
        }
        return report;
    }

    private static bool IsHowTested(string key) => key.StartsWith("how", StringComparison.OrdinalIgnoreCase);

    private static PullRequestReport WithValue(PullRequestReport report, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return report;
        return IsHowTested(key)
            ? report with { HowTested = report.HowTested ?? value.Trim() }
            : report with { DocsImpact = report.DocsImpact ?? value.Trim() };
    }
}
