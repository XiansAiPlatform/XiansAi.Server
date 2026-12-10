using System.IO.Compression;
using System.Text.Json;
using Shared.Configuration;
using Shared.Data.Models;
using Shared.Services.Privacy;
using Shared.Services.Privacy.Export;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy.Export;

public class PrivacyExporterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 30, 0, TimeSpan.Zero);

    private readonly PrivacySubject _subject = new() { UserIds = ["google|9"], Emails = ["alice@example.com"] };
    private readonly PrivacyScope _scope = new() { TenantIds = ["tenant-a", "tenant-b"], AllTenants = false, IncludeAccount = false };
    private readonly List<string> _calls = [];

    private sealed class FakeContributor(
        string name, int order, List<string> calls, Func<IExportWriter, CancellationToken, Task>? export = null)
        : IPersonalDataContributor
    {
        public string Name => name;
        public int Order => order;
        public PrivacySubject? Subject { get; private set; }
        public PrivacyScope? Scope { get; private set; }

        public Task ExportAsync(PrivacySubject subject, PrivacyScope scope, IExportWriter writer, CancellationToken cancellationToken)
        {
            calls.Add(name);
            Subject = subject;
            Scope = scope;
            return export?.Invoke(writer, cancellationToken) ?? Task.CompletedTask;
        }

        public Task<ContributorErasureResult> EraseAsync(PrivacySubject subject, PrivacyScope scope, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private FakeContributor Contributor(string name, int order, Func<IExportWriter, CancellationToken, Task>? export = null) =>
        new(name, order, _calls, export);

    private static Func<IExportWriter, CancellationToken, Task> Writes(params string[] paths) => async (writer, ct) =>
    {
        foreach (var path in paths)
        {
            await writer.WriteJsonAsync(path, new { Path = path }, ct);
        }
    };

    private PrivacyExportContext Context(string requestId = "req-1") => new(requestId, _subject, _scope);

    private static PrivacyExporter Exporter(params IPersonalDataContributor[] contributors) =>
        ExporterWith(new PrivacyOptions(), contributors);

    private static PrivacyExporter ExporterWith(PrivacyOptions options, params IPersonalDataContributor[] contributors) =>
        new(contributors, new FixedTimeProvider(Now), options);

    private static string Readme(ZipArchive zip)
    {
        using var reader = new StreamReader(zip.GetEntry(PrivacyExportReadme.Path)!.Open());
        return reader.ReadToEnd();
    }

    private static async Task<ZipArchive> ExportAsync(PrivacyExporter exporter, PrivacyExportContext context)
    {
        var output = new AsyncOnlyOutputStream();
        await exporter.ExportAsync(context, output, CancellationToken.None);
        return new ZipArchive(new MemoryStream(output.ToArray()), ZipArchiveMode.Read);
    }

    private static JsonElement Manifest(ZipArchive zip)
    {
        using var reader = new StreamReader(zip.GetEntry(PrivacyExporter.ManifestPath)!.Open());
        return JsonDocument.Parse(reader.ReadToEnd()).RootElement.Clone();
    }

    [Fact]
    public void Rejects_missing_dependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new PrivacyExporter(null!, TimeProvider.System, new PrivacyOptions()));
        Assert.Throws<ArgumentNullException>(() => new PrivacyExporter([], null!, new PrivacyOptions()));
        Assert.Throws<ArgumentNullException>(() => new PrivacyExporter([], TimeProvider.System, null!));
    }

    [Fact]
    public async Task Puts_each_contributors_entries_in_its_own_folder()
    {
        var exporter = Exporter(
            Contributor("conversations", 1, Writes("data.json", "threads/0001.json")),
            Contributor("contacts", 2, Writes("data.json")));

        using var zip = await ExportAsync(exporter, Context());

        Assert.Equal(
            ["conversations/data.json", "conversations/threads/0001.json", "contacts/data.json", "README.txt", "manifest.json"],
            zip.Entries.Select(entry => entry.FullName));
    }

    [Fact]
    public async Task Runs_contributors_by_order_then_name()
    {
        var exporter = Exporter(
            Contributor("account", 100),
            Contributor("zeta", 1),
            Contributor("alpha", 1),
            Contributor("conversations", 0));

        using var zip = await ExportAsync(exporter, Context());

        Assert.Equal(["conversations", "alpha", "zeta", "account"], _calls);
    }

    [Fact]
    public async Task Passes_the_subject_and_scope_to_every_contributor()
    {
        var first = Contributor("first", 1);
        var second = Contributor("second", 2);

        using var zip = await ExportAsync(Exporter(first, second), Context());

        Assert.Same(_subject, first.Subject);
        Assert.Same(_scope, first.Scope);
        Assert.Same(_subject, second.Subject);
        Assert.Same(_scope, second.Scope);
    }

    [Fact]
    public async Task Writes_the_manifest_last_with_request_scope_and_counts()
    {
        var exporter = Exporter(
            Contributor("conversations", 1, Writes("a.json", "b.json")),
            Contributor("contacts", 2),
            Contributor("account", 3, async (writer, ct) =>
                await writer.WriteFileAsync("photo.bin", new MemoryStream([1, 2, 3]), ct)));

        using var zip = await ExportAsync(exporter, Context("req-42"));
        var manifest = Manifest(zip);

        Assert.Equal("manifest.json", zip.Entries[^1].FullName);
        Assert.Equal(PrivacyExporter.FormatVersion, manifest.GetProperty("formatVersion").GetInt32());
        Assert.Equal("req-42", manifest.GetProperty("requestId").GetString());
        Assert.Equal(Now, manifest.GetProperty("generatedAt").GetDateTimeOffset());

        var scope = manifest.GetProperty("scope");
        Assert.False(scope.GetProperty("allTenants").GetBoolean());
        Assert.False(scope.GetProperty("includeAccount").GetBoolean());
        Assert.Equal(["tenant-a", "tenant-b"], scope.GetProperty("tenantIds").EnumerateArray().Select(t => t.GetString()));

        var contributors = manifest.GetProperty("contributors").EnumerateArray()
            .Select(c => (c.GetProperty("name").GetString(), c.GetProperty("order").GetInt32(), c.GetProperty("entries").GetInt32()))
            .ToList();
        Assert.Equal([("conversations", 1, 2), ("contacts", 2, 0), ("account", 3, 1)], contributors);
        Assert.Equal(3, manifest.GetProperty("totalEntries").GetInt32());
    }

    [Fact]
    public async Task The_manifest_holds_no_identifiers_of_the_person()
    {
        using var zip = await ExportAsync(Exporter(Contributor("contacts", 1, Writes("a.json"))), Context());

        using var reader = new StreamReader(zip.GetEntry(PrivacyExporter.ManifestPath)!.Open());
        var text = reader.ReadToEnd();

        Assert.DoesNotContain("alice", text);
        Assert.DoesNotContain("google|9", text);
    }

    [Fact]
    public async Task With_no_contributors_the_export_holds_only_the_readme_and_manifest()
    {
        using var zip = await ExportAsync(Exporter(), Context());

        Assert.Equal(["README.txt", "manifest.json"], zip.Entries.Select(entry => entry.FullName));
        Assert.Equal(0, Manifest(zip).GetProperty("totalEntries").GetInt32());
        Assert.Contains("(no data areas were exported)", Readme(zip));
    }

    [Fact]
    public async Task The_readme_lists_each_area_with_its_file_count_and_explains_the_format()
    {
        var exporter = Exporter(
            Contributor("conversations", 1, Writes("a.json", "b.json")),
            Contributor("contacts", 2, Writes("a.json")),
            Contributor("account", 3));

        using var zip = await ExportAsync(exporter, Context("req-42"));
        var readme = Readme(zip);

        Assert.Contains("Request: req-42", readme);
        Assert.Contains("Created: 2026-12-03 10:30:00 UTC", readme);
        Assert.Matches(@"conversations/\s+2 files", readme);
        Assert.Matches(@"contacts/\s+1 file\b", readme);
        Assert.Matches(@"account/\s+0 files", readme);
        Assert.Contains("$oid", readme);
        Assert.Contains("$date", readme);
        Assert.Contains("never included", readme);
    }

    [Fact]
    public async Task The_readme_holds_no_identifiers_of_the_person()
    {
        using var zip = await ExportAsync(Exporter(Contributor("contacts", 1, Writes("a.json"))), Context());
        var readme = Readme(zip);

        Assert.DoesNotContain("alice", readme);
        Assert.DoesNotContain("google|9", readme);
        Assert.DoesNotContain("tenant-a", readme);
    }

    [Fact]
    public async Task The_readme_links_to_the_privacy_notice_when_one_is_set()
    {
        var options = new PrivacyOptions { PrivacyNoticeUrl = "https://example.com/privacy" };

        using var zip = await ExportAsync(ExporterWith(options), Context());

        Assert.Contains("described in the privacy notice:", Readme(zip));
        Assert.Contains("  https://example.com/privacy", Readme(zip));
    }

    [Fact]
    public async Task Without_a_privacy_notice_the_readme_points_to_the_operator()
    {
        using var zip = await ExportAsync(Exporter(), Context());

        Assert.Contains("privacy notice of the organisation that runs this service", Readme(zip));
        Assert.DoesNotContain("http", Readme(zip));
    }

    [Fact]
    public async Task The_readme_is_utf8_text_without_a_byte_order_mark()
    {
        using var zip = await ExportAsync(Exporter(), Context());
        using var content = zip.GetEntry(PrivacyExportReadme.Path)!.Open();

        Assert.Equal((byte)'Y', (byte)content.ReadByte());
    }

    [Fact]
    public async Task A_failing_contributor_leaves_a_zip_that_cannot_be_opened()
    {
        var output = new AsyncOnlyOutputStream();
        var exporter = Exporter(
            Contributor("contacts", 1, Writes("a.json")),
            Contributor("documents", 2, (_, _) => throw new InvalidOperationException("boom")),
            Contributor("account", 3));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => exporter.ExportAsync(Context(), output, CancellationToken.None));

        Assert.Equal(["contacts", "documents"], _calls);
        Assert.True(output.BytesWritten > 0);
        Assert.Throws<InvalidDataException>(
            () => new ZipArchive(new MemoryStream(output.ToArray()), ZipArchiveMode.Read));
    }

    [Theory]
    [InlineData("bad name")]
    [InlineData("tenant:agent")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("manifest.json")]
    [InlineData("MANIFEST.JSON")]
    [InlineData("README.txt")]
    [InlineData("readme.TXT")]
    public async Task An_invalid_or_reserved_contributor_name_fails_before_anything_is_written(string name)
    {
        var output = new AsyncOnlyOutputStream();
        var exporter = Exporter(Contributor("contacts", 1, Writes("a.json")), Contributor(name, 2));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => exporter.ExportAsync(Context(), output, CancellationToken.None));

        Assert.Empty(_calls);
        Assert.Equal(0, output.BytesWritten);
    }

    [Fact]
    public async Task Contributor_names_used_twice_ignoring_case_fail_before_anything_is_written()
    {
        var output = new AsyncOnlyOutputStream();
        var exporter = Exporter(Contributor("contacts", 1), Contributor("Contacts", 2));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => exporter.ExportAsync(Context(), output, CancellationToken.None));

        Assert.Equal(0, output.BytesWritten);
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData("/root.json")]
    [InlineData("a\\b.json")]
    public async Task A_contributor_cannot_write_outside_its_folder(string path)
    {
        var exporter = Exporter(Contributor("contacts", 1, Writes(path)));

        await Assert.ThrowsAsync<ArgumentException>(
            () => exporter.ExportAsync(Context(), new AsyncOnlyOutputStream(), CancellationToken.None));
    }

    [Fact]
    public async Task A_contributor_writing_the_same_path_twice_fails()
    {
        var exporter = Exporter(Contributor("contacts", 1, Writes("a.json", "A.json")));

        await Assert.ThrowsAsync<ArgumentException>(
            () => exporter.ExportAsync(Context(), new AsyncOnlyOutputStream(), CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Rejects_a_blank_request_id(string requestId)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => Exporter().ExportAsync(Context(requestId), new AsyncOnlyOutputStream(), CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_missing_arguments()
    {
        var exporter = Exporter();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => exporter.ExportAsync(null!, new AsyncOnlyOutputStream(), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => exporter.ExportAsync(Context(), null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => exporter.ExportAsync(new PrivacyExportContext("r", null!, _scope), new AsyncOnlyOutputStream(), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => exporter.ExportAsync(new PrivacyExportContext("r", _subject, null!), new AsyncOnlyOutputStream(), CancellationToken.None));
    }

    [Fact]
    public async Task Stops_when_cancelled_between_contributors()
    {
        using var cancellation = new CancellationTokenSource();
        var exporter = Exporter(
            Contributor("contacts", 1, (_, _) =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            }),
            Contributor("account", 2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => exporter.ExportAsync(Context(), new AsyncOnlyOutputStream(), cancellation.Token));

        Assert.Equal(["contacts"], _calls);
    }

    [Fact]
    public async Task Streams_a_large_export_while_it_is_being_produced()
    {
        const long size = 16L * 1024 * 1024;
        var source = new GeneratedContentStream(size);
        long? readWhenFirstMegabyteSent = null;
        var output = new AsyncOnlyOutputStream
        {
            Discard = true,
            OnWrite = total =>
            {
                if (total >= 1024 * 1024 && readWhenFirstMegabyteSent == null)
                {
                    readWhenFirstMegabyteSent = source.BytesRead;
                }
            }
        };
        var exporter = Exporter(Contributor("files", 1, async (writer, ct) =>
            await writer.WriteFileAsync("big.bin", source, ct)));

        await exporter.ExportAsync(Context(), output, CancellationToken.None);

        // Data reached the output long before the whole file was read, so the export was never held in memory.
        Assert.NotNull(readWhenFirstMegabyteSent);
        Assert.True(readWhenFirstMegabyteSent < size / 2, $"Only sent after reading {readWhenFirstMegabyteSent} bytes.");
        Assert.Equal(size, source.BytesRead);
        Assert.True(output.BytesWritten > size);
    }
}
