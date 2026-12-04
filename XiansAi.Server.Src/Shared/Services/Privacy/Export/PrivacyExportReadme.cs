using System.Globalization;
using System.Text;

namespace Shared.Services.Privacy.Export;

/// <summary>
/// Builds the export's <c>README.txt</c>: what the archive holds and how to read it.
/// </summary>
/// <remarks>
/// It explains the format only and makes no statements about purposes, recipients, retention or rights. That GDPR
/// Art. 15 information depends on each deployment and is given by the operator's privacy notice, which the README
/// links to when <c>Privacy:PrivacyNoticeUrl</c> is set. It holds no identifiers of the person.
/// </remarks>
public static class PrivacyExportReadme
{
    public const string Path = "README.txt";

    public static string Build(
        string requestId,
        DateTimeOffset generatedAt,
        IReadOnlyList<PrivacyExportManifestContributor> contributors,
        string? privacyNoticeUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(contributors);

        var text = new StringBuilder();
        text.AppendLine("Your personal data");
        text.AppendLine("==================");
        text.AppendLine();
        text.AppendLine("This archive is a copy of the personal data this Xians deployment holds about you.");
        text.Append("Request: ").AppendLine(requestId);
        text.Append("Created: ").AppendLine(generatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        text.AppendLine();

        text.AppendLine("What is in it");
        text.AppendLine("-------------");
        text.AppendLine("Each folder holds one area of data. Inside, each database collection has its own folder of JSON");
        text.AppendLine("files named 0001.json, 0002.json and so on, with up to 500 records per file.");
        text.AppendLine();
        if (contributors.Count == 0)
        {
            text.AppendLine("  (no data areas were exported)");
        }
        else
        {
            var width = contributors.Max(contributor => contributor.Name.Length) + 1;
            foreach (var contributor in contributors)
            {
                var files = contributor.Entries == 1 ? "file" : "files";
                text.Append("  ").Append((contributor.Name + "/").PadRight(width + 1))
                    .Append(contributor.Entries.ToString(CultureInfo.InvariantCulture)).Append(' ').AppendLine(files);
            }
        }

        text.AppendLine();
        text.AppendLine("  manifest.json  the same list in machine-readable form, with the request scope");
        text.AppendLine("  README.txt     this file");
        text.AppendLine();
        text.AppendLine("An area listed with 0 files was checked and nothing about you was found, so it has no folder.");
        text.AppendLine();

        text.AppendLine("Reading the files");
        text.AppendLine("-----------------");
        text.AppendLine("The files are UTF-8 JSON. Database records use MongoDB extended JSON, where some values are");
        text.AppendLine("wrapped to keep their type:");
        text.AppendLine();
        text.AppendLine("  {\"$oid\": \"64b7f0c2a1b2c3d4e5f60718\"}       a record ID");
        text.AppendLine("  {\"$date\": \"2024-01-02T03:04:05Z\"}         a date and time in UTC");
        text.AppendLine("  {\"$numberDecimal\": \"12.50\"}               an exact decimal number");
        text.AppendLine("  {\"$binary\": {\"base64\": \"...\", ...}}      binary data, base64-encoded");
        text.AppendLine();
        text.AppendLine("Secrets, such as API keys and stored secret values, are never included. Credential headers");
        text.AppendLine("in webhook records are shown as ***.");
        text.AppendLine();

        text.AppendLine("Your rights");
        text.AppendLine("-----------");
        if (string.IsNullOrWhiteSpace(privacyNoticeUrl))
        {
            text.AppendLine("Why this data is processed, who receives it, how long it is kept, your rights and how to");
            text.AppendLine("complain are described in the privacy notice of the organisation that runs this service.");
        }
        else
        {
            text.AppendLine("Why this data is processed, who receives it, how long it is kept, your rights and how to");
            text.AppendLine("complain are described in the privacy notice:");
            text.AppendLine();
            text.Append("  ").AppendLine(privacyNoticeUrl);
        }

        return text.ToString();
    }
}
