using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MongoDB.Bson;
using Shared.Services.Privacy.Export;
using Xunit;

namespace Tests.UnitTests.Shared.Privacy.Export;

public class ZipExportWriterTests
{
    private enum Colour { DarkRed }

    private sealed record Sample(string FirstName, Colour Colour, string Note);

    /// <summary>Opens a ZIP in Create mode on an output that rejects synchronous writes, as an HTTP response does.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly AsyncOutputStream _stream;
        private ZipArchive? _archive;

        private Harness(AsyncOnlyOutputStream output, AsyncOutputStream stream)
        {
            Output = output;
            _stream = stream;
        }

        public AsyncOnlyOutputStream Output { get; }
        public ZipExportWriter Writer { get; private set; } = null!;

        public static async Task<Harness> CreateAsync()
        {
            var output = new AsyncOnlyOutputStream();
            var harness = new Harness(output, new AsyncOutputStream(output));
            harness._archive = await ZipArchive.CreateAsync(
                harness._stream, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, CancellationToken.None);
            harness.Writer = new ZipExportWriter(harness._archive);
            return harness;
        }

        /// <summary>Finishes the ZIP and opens it for reading.</summary>
        public async Task<ZipArchive> FinishAsync()
        {
            await _archive!.DisposeAsync();
            _archive = null;
            await _stream.FlushAsync(CancellationToken.None);
            return new ZipArchive(new MemoryStream(Output.ToArray()), ZipArchiveMode.Read);
        }

        public async ValueTask DisposeAsync()
        {
            if (_archive != null)
            {
                await _archive.DisposeAsync();
            }
        }
    }

    private static byte[] ReadBytes(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path) ?? throw new Xunit.Sdk.XunitException($"No entry '{path}'.");
        using var content = entry.Open();
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        return copy.ToArray();
    }

    private static string ReadText(ZipArchive zip, string path) => Encoding.UTF8.GetString(ReadBytes(zip, path));

    [Fact]
    public void Rejects_a_missing_archive()
    {
        Assert.Throws<ArgumentNullException>(() => new ZipExportWriter(null!));
    }

    [Theory]
    [InlineData(ZipArchiveMode.Read)]
    [InlineData(ZipArchiveMode.Update)]
    public void Rejects_an_archive_not_in_create_mode(ZipArchiveMode mode)
    {
        var bytes = new MemoryStream();
        using (new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
        }

        bytes.Position = 0;
        using var archive = new ZipArchive(bytes, mode, leaveOpen: true);

        Assert.Throws<ArgumentException>(() => new ZipExportWriter(archive));
    }

    [Fact]
    public async Task Writes_objects_as_indented_camel_case_json_with_enums_as_text()
    {
        await using var harness = await Harness.CreateAsync();

        await harness.Writer.WriteJsonAsync(
            "sample.json", new Sample("Alice", Colour.DarkRed, "café <b>"), CancellationToken.None);

        using var zip = await harness.FinishAsync();
        var text = ReadText(zip, "sample.json");
        using var json = JsonDocument.Parse(text);

        Assert.Equal("Alice", json.RootElement.GetProperty("firstName").GetString());
        Assert.Equal("DarkRed", json.RootElement.GetProperty("colour").GetString());
        Assert.Contains("\n", text);
        Assert.Contains("café <b>", text);
    }

    [Fact]
    public async Task Writes_a_mongodb_document_as_relaxed_extended_json()
    {
        await using var harness = await Harness.CreateAsync();
        var document = new BsonDocument
        {
            { "_id", ObjectId.Parse("64b7f0c2a1b2c3d4e5f60718") },
            { "created_at", new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc) },
            { "count", 5 },
            { "participant_id", "alice@example.com" }
        };

        await harness.Writer.WriteJsonAsync("doc.json", document, CancellationToken.None);

        using var zip = await harness.FinishAsync();
        using var json = JsonDocument.Parse(ReadText(zip, "doc.json"));
        var root = json.RootElement;

        Assert.Equal("64b7f0c2a1b2c3d4e5f60718", root.GetProperty("_id").GetProperty("$oid").GetString());
        Assert.Equal("2024-01-02T03:04:05Z", root.GetProperty("created_at").GetProperty("$date").GetString());
        Assert.Equal(5, root.GetProperty("count").GetInt32());
        Assert.Equal("alice@example.com", root.GetProperty("participant_id").GetString());
    }

    [Fact]
    public async Task Writes_a_sequence_of_mongodb_documents_as_a_json_array()
    {
        await using var harness = await Harness.CreateAsync();

        static IEnumerable<BsonDocument> Documents()
        {
            for (var index = 1; index <= 3; index++)
            {
                yield return new BsonDocument { { "n", index } };
            }
        }

        await harness.Writer.WriteJsonAsync("docs.json", Documents(), CancellationToken.None);

        using var zip = await harness.FinishAsync();
        using var json = JsonDocument.Parse(ReadText(zip, "docs.json"));

        Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
        Assert.Equal([1, 2, 3], json.RootElement.EnumerateArray().Select(item => item.GetProperty("n").GetInt32()));
    }

    [Fact]
    public async Task Writes_an_empty_sequence_of_documents_as_an_empty_array()
    {
        await using var harness = await Harness.CreateAsync();

        await harness.Writer.WriteJsonAsync("empty.json", new List<BsonDocument>(), CancellationToken.None);

        using var zip = await harness.FinishAsync();
        Assert.Equal("[]", ReadText(zip, "empty.json"));
    }

    [Fact]
    public async Task Json_entries_have_no_byte_order_mark()
    {
        await using var harness = await Harness.CreateAsync();

        await harness.Writer.WriteJsonAsync("doc.json", new BsonDocument { { "a", 1 } }, CancellationToken.None);
        await harness.Writer.WriteJsonAsync("obj.json", new { A = 1 }, CancellationToken.None);

        using var zip = await harness.FinishAsync();
        Assert.Equal((byte)'{', ReadBytes(zip, "doc.json")[0]);
        Assert.Equal((byte)'{', ReadBytes(zip, "obj.json")[0]);
    }

    [Fact]
    public async Task Copies_files_unchanged()
    {
        await using var harness = await Harness.CreateAsync();
        var content = new byte[300_000];
        new Random(7).NextBytes(content);

        await harness.Writer.WriteFileAsync("files/upload.bin", new MemoryStream(content), CancellationToken.None);

        using var zip = await harness.FinishAsync();
        Assert.Equal(content, ReadBytes(zip, "files/upload.bin"));
    }

    [Fact]
    public async Task Counts_entries_and_keeps_them_in_write_order()
    {
        await using var harness = await Harness.CreateAsync();

        await harness.Writer.WriteJsonAsync("b.json", new { }, CancellationToken.None);
        await harness.Writer.WriteFileAsync("a.bin", new MemoryStream([1]), CancellationToken.None);
        Assert.Equal(2, harness.Writer.EntryCount);

        using var zip = await harness.FinishAsync();
        Assert.Equal(["b.json", "a.bin"], zip.Entries.Select(entry => entry.FullName));
    }

    [Theory]
    [InlineData("data.json")]
    [InlineData("DATA.JSON")]
    public async Task Rejects_a_path_already_written_ignoring_case(string second)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.Writer.WriteJsonAsync("data.json", new { }, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => harness.Writer.WriteJsonAsync(second, new { }, CancellationToken.None));

        Assert.Contains("already written", exception.Message);
        Assert.Equal(1, harness.Writer.EntryCount);
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData("/absolute.json")]
    [InlineData("a\\b.json")]
    [InlineData("CON")]
    public async Task Rejects_invalid_paths_without_creating_an_entry(string path)
    {
        await using var harness = await Harness.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(
            () => harness.Writer.WriteJsonAsync(path, new { }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => harness.Writer.WriteFileAsync(path, new MemoryStream(), CancellationToken.None));

        Assert.Equal(0, harness.Writer.EntryCount);
        using var zip = await harness.FinishAsync();
        Assert.Empty(zip.Entries);
    }

    [Fact]
    public async Task Rejects_null_data_and_content()
    {
        await using var harness = await Harness.CreateAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => harness.Writer.WriteJsonAsync("a.json", null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => harness.Writer.WriteFileAsync("a.bin", null!, CancellationToken.None));
    }

    [Fact]
    public async Task Stops_when_cancelled()
    {
        await using var harness = await Harness.CreateAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Writer.WriteJsonAsync("a.json", new { }, cancelled.Token));
    }

    // Regression: closing an entry used to write the compressor's remaining output synchronously, which for a
    // large entry exceeded AsyncOutputStream.MaxPendingBytes and failed the export.
    [Theory]
    [InlineData(16 * 1024 * 1024)]
    [InlineData(40 * 1024 * 1024)]
    public async Task Large_entries_close_without_a_large_synchronous_write(int size)
    {
        await using var harness = await Harness.CreateAsync();
        var source = new GeneratedContentStream(size);

        await harness.Writer.WriteFileAsync("files/big.bin", source, CancellationToken.None);
        await harness.Writer.WriteJsonAsync(
            "docs.json",
            Enumerable.Range(0, 20_000).Select(index => new BsonDocument { { "n", index }, { "text", new string('x', 200) } }),
            CancellationToken.None);

        using var zip = await harness.FinishAsync();
        Assert.Equal(size, zip.GetEntry("files/big.bin")!.Length);
        Assert.Equal(2, zip.Entries.Count);
    }

    [Fact]
    public async Task Never_writes_synchronously_to_the_output()
    {
        await using var harness = await Harness.CreateAsync();

        for (var index = 0; index < 50; index++)
        {
            await harness.Writer.WriteJsonAsync($"entries/{index:D4}.json", new { Index = index }, CancellationToken.None);
        }

        await harness.Writer.WriteFileAsync(
            "files/big.bin", new GeneratedContentStream(2_000_000), CancellationToken.None);

        // AsyncOnlyOutputStream throws on any synchronous write, so reaching here and reading the ZIP back proves it.
        using var zip = await harness.FinishAsync();
        Assert.Equal(51, zip.Entries.Count);
    }
}
