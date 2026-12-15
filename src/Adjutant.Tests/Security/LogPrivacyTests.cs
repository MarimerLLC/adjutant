using System.Text.RegularExpressions;

namespace Adjutant.Tests.Security;

/// <summary>
/// Log messages must not carry personal data: search queries, subjects, names, addresses,
/// message bodies or file names. Log IDs, counts and lengths instead.
/// </summary>
[TestClass]
public class LogPrivacyTests
{
    private static readonly Regex LogCall = new(@"\bLog(Trace|Debug|Information|Warning|Error|Critical)\(");
    private static readonly Regex StringLiteral = new(@"""((?:[^""\\]|\\.)*)""");
    private static readonly Regex ForbiddenPlaceholder = new(
        @"\{(Query|SearchQuery|Subject|DisplayName|MailtoUrl|FileName|Email|EmailAddress|Recipient|Recipients|To|From|Body|Topics|Comment)(?:[,:][^}]*)?\}");

    [TestMethod]
    public void LogTemplatesHaveNoPersonalDataPlaceholders()
    {
        var src = FindSourceDirectory();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts[0] == "Adjutant.Tests" || parts.Contains("obj") || parts.Contains("bin"))
                continue;

            var content = File.ReadAllText(file);
            foreach (Match call in LogCall.Matches(content))
            {
                // The message template is the first string literal after the call.
                var template = StringLiteral.Match(content, call.Index + call.Length);
                if (template.Success && ForbiddenPlaceholder.IsMatch(template.Groups[1].Value))
                {
                    var line = content.AsSpan(0, call.Index).Count('\n') + 1;
                    offenders.Add($"{relative}:{line}");
                }
            }
        }

        Assert.AreEqual(0, offenders.Count,
            "Log templates with personal-data placeholders:\n" + string.Join("\n", offenders));
    }

    private static string FindSourceDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "Adjutant.Core")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not find the src directory.");
    }
}
