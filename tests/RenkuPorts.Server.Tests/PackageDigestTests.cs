using System.Text;
using RenkuPorts.Server.Services;

namespace RenkuPorts.Server.Tests;

/// <summary>The timestamp classifier, the package listing parser and the digest, without a database.</summary>
/// <remarks>In the Database collection anyway: the verifier there empties the tools' attribute directory, which this test's extractions use.</remarks>
[Collection("Database")]
public class PackageDigestTests
{
    private static Task<FileDiff> Diff(string a, string b) =>
        PackageDigest.CompareBytesAsync("p.hpkg", "f", new MemoryStream(Encoding.Latin1.GetBytes(a)), new MemoryStream(Encoding.Latin1.GetBytes(b)), default);

    [Theory]
    [InlineData("built Nov 17 2026 21:13:05 ok", "built Nov 17 2026 21:14:22 ok")] // __DATE__ __TIME__
    [InlineData("v1 (Nov  7 2026)", "v1 (Nov 17 2026)")]                            // __DATE__, space-padded day
    [InlineData("at 2026-11-17T21:13:05Z.", "at 2026-11-18T01:02:03Z.")]            // ISO 8601
    [InlineData("date 2026-11-17 x", "date 2026-11-18 x")]
    [InlineData("Tue Nov 17 21:13:05 2026", "Wed Nov 18 01:00:00 2026")]            // asctime
    [InlineData("Tue Nov 17 21:13:05 UTC 2026", "Tue Nov 17 22:00:00 UTC 2026")]    // date(1)
    [InlineData("mtime=1763413985;", "mtime=1763414000;")]                          // epoch seconds
    [InlineData("ms 1763413985123 x", "ms 1763413999999 x")]                        // epoch milliseconds
    [InlineData("\0\x01bin\0 12:00:01 \x7f\0 and later 21:00:00", "\0\x01bin\0 12:30:59 \x7f\0 and later 22:10:00")] // two runs, binary around
    public async Task Timestamp_differences_are_recognised(string a, string b)
    {
        var d = await Diff(a, b);
        Assert.True(d.TimestampLike, string.Join(" | ", d.Runs.Select(r => $"{r.Offset}: {r.A} / {r.B}")));
        Assert.NotEmpty(d.Runs);
    }

    [Theory]
    [InlineData("version 1.2.3", "version 1.2.4")]                   // a version, not a date
    [InlineData("built Nov 17 2026", "built Nov 17 2026!")]          // sizes differ
    [InlineData("at 12:00:00 x", "at 12:00:0x x")]                   // a time on one side only
    [InlineData("9876543210", "9876543211")]                         // ten digits, but not an epoch between 2001 and 2033
    [InlineData("id 1763413985 and 0123456789abcdef0123456789abcdef0123", "id 1763413985 and fedcba9876543210fedcba9876543210fe32")] // long run
    [InlineData("\x01\x02\x03\x04", "\x01\x09\x03\x04")]             // a binary byte
    public async Task Other_differences_are_not(string a, string b) => Assert.False((await Diff(a, b)).TimestampLike);

    [Fact]
    public async Task Many_scattered_runs_are_not_a_timestamp()
    {
        var a = string.Concat(Enumerable.Repeat("t=10:00:00;", 70));
        var b = string.Concat(Enumerable.Repeat("t=11:00:00;", 70));
        var d = await Diff(a, b);
        Assert.False(d.TimestampLike);
        Assert.Equal(PackageDigest.ShownRuns, d.Runs.Count);
    }

    [Fact]
    public async Task Identical_bytes_have_no_runs() => Assert.Empty((await Diff("same", "same")).Runs);

    /// <summary>A 24-byte pyc: magic, <paramref name="flags"/>, source mtime <paramref name="mtime"/>, size, then 8 code bytes with <paramref name="at20"/> at offset 20.</summary>
    private static byte[] Pyc(int flags, int mtime, byte at20 = 0) =>
        [0x2b, 0x0e, 0x0d, 0x0a, .. BitConverter.GetBytes(flags), .. BitConverter.GetBytes(mtime), 0x10, 0, 0, 0, 0xe3, 0, 0, 0, at20, 0, 0, 0];

    private static async Task<(bool SameSha, FileDiff Diff)> ComparePyc(byte[] a, byte[] b, string path = "lib/python3.14/m.cpython-314.pyc") =>
        (await PackageDigest.FileSha256Async(path, new MemoryStream(a), default) == await PackageDigest.FileSha256Async(path, new MemoryStream(b), default),
         await PackageDigest.CompareBytesAsync("p.hpkg", path, new MemoryStream(a), new MemoryStream(b), default));

    [Fact]
    public async Task Timestamp_pyc_ignores_its_source_mtime()
    {
        var (same, d) = await ComparePyc(Pyc(0, 1763413985), Pyc(0, 1763414000));
        Assert.True(same);
        Assert.Empty(d.Runs);
    }

    [Fact]
    public async Task Pyc_mtime_bytes_count_elsewhere()
    {
        var (same, d) = await ComparePyc(Pyc(1, 1763413985), Pyc(1, 1763414000)); // hash-based: bytes 8-15 are the source hash
        Assert.False(same);
        Assert.Equal(8, Assert.Single(d.Runs).Offset);
        (same, d) = await ComparePyc(Pyc(0, 1763413985), Pyc(0, 1763414000), "lib/m.py"); // not a pyc
        Assert.False(same);
        Assert.Single(d.Runs);
    }

    [Fact]
    public async Task Timestamp_pyc_differing_in_code_still_differs()
    {
        var (same, d) = await ComparePyc(Pyc(0, 1763413985, 1), Pyc(0, 1763414000, 2));
        Assert.False(same);
        Assert.Equal(20, Assert.Single(d.Runs).Offset); // the mtime run is not reported
    }

    private const string ListA = """
        package-attributes:
        	name: xxhash
        	summary: A fast hash
        	build date: 2026-11-17 22:48:36
        	version: 0.8.3-1
        	packager: RenkuPorts Builder vm1 <noreply@renkuos.org>
        	provides: xxhash = 0.8.3
        bin                                      0  2026-11-17 22:48:36  drwxr-xr-x
          <BEOS:TYPE                            31  'MIMS'>
          xxh128sum                              0  2026-11-17 22:48:36  lrwxrwxrwx  -> xxhsum
            <BEOS:TYPE                          29  'MIMS'>
          xxhsum                             94208  2026-11-17 22:48:36  -rwxr-xr-x
        lib                                      0  2026-11-17 22:48:36  drwxr-xr-x
          a file                                10  2026-11-17 22:48:36  -rw-r--r--
        .PackageInfo                           750  2026-11-17 22:48:37  -rw-r--r--
        """;

    [Fact]
    public void Listing_parses_paths_attributes_and_links_and_drops_times()
    {
        var entries = PackageDigest.ParseContents(ListA)!;
        Assert.Equal(["bin", "bin/xxh128sum", "bin/xxhsum", "lib", "lib/a file", ".PackageInfo"], entries.Select(e => e.Path));
        Assert.Equal("drwxr-xr-x 0 [BEOS:TYPE:'MIMS':31]", entries[0].Record);
        Assert.Equal("lrwxrwxrwx 0 -> xxhsum [BEOS:TYPE:'MIMS':29]", entries[1].Record);
        Assert.Equal("-rwxr-xr-x 94208", entries[2].Record);
        Assert.Equal("name: xxhash\nsummary: A fast hash\nversion: 0.8.3-1\nprovides: xxhash = 0.8.3", PackageDigest.Metadata(ListA.Split("bin ")[0]));

        var later = PackageDigest.ParseContents(ListA.Replace("2026-11-17 22:48:3", "2027-01-02 03:04:0"))!;
        Assert.Equal(PackageDigest.Hash(new("m", entries, false)), PackageDigest.Hash(new("m", later, false)));
        var chmod = PackageDigest.ParseContents(ListA.Replace("94208  2026-11-17 22:48:36  -rwxr-xr-x", "94208  2026-11-17 22:48:36  -rw-r--r--"))!;
        Assert.NotEqual(PackageDigest.Hash(new("m", entries, false)), PackageDigest.Hash(new("m", chmod, false)));
        Assert.Null(PackageDigest.ParseContents("garbage line\n"));
    }

    /// <summary>A multi-line description (binutils, coreutils, ...) goes on in untabbed lines, blank ones included.</summary>
    private const string MultiLine = """
        package-attributes:
        	name: binutils
        	description: The GNU Binutils.

        The main ones are:
        - ld - the GNU linker.
        Build time: whatever, release date: never
        	vendor: Haiku Project
        	packager: RenkuPorts Builder vm1 <noreply@renkuos.org>
        bin                                      0  2026-11-17 22:48:36  drwxr-xr-x
          ld                                 94208  2026-11-17 22:48:36  -rwxr-xr-x
        .PackageInfo                           750  2026-11-17 22:48:37  -rw-r--r--
        """;

    [Fact]
    public void Listing_skips_the_continuation_lines_of_multi_line_metadata_but_metadata_keeps_them()
    {
        Assert.Equal(["bin", "bin/ld", ".PackageInfo"], PackageDigest.ParseContents(MultiLine)!.Select(e => e.Path));
        var meta = PackageDigest.Metadata(MultiLine.Split("bin ")[0]);
        Assert.Equal("name: binutils\ndescription: The GNU Binutils.\nThe main ones are:\n- ld - the GNU linker.\nBuild time: whatever, release date: never\nvendor: Haiku Project", meta);
        Assert.NotEqual(meta, PackageDigest.Metadata(MultiLine.Split("bin ")[0].Replace("GNU linker", "GNU linker!")));

        Assert.Null(PackageDigest.ParseContents(MultiLine + "\nstray text after the entries\n", out var bad)); // only the metadata block may hold free text
        Assert.Equal("stray text after the entries", bad);
        Assert.Null(PackageDigest.ParseContents("The main ones are:\n" + MultiLine.Split("\n", 2)[1])); // nor without a package-attributes: header
    }

    [Fact]
    public async Task A_raw_comparison_says_so_and_why()
    {
        var dir = Directory.CreateTempSubdirectory("raw-").FullName;
        var (da, db) = (Directory.CreateDirectory(Path.Combine(dir, "a")).FullName, Directory.CreateDirectory(Path.Combine(dir, "b")).FullName);
        const string pkg = "p-1-1-arm64.hpkg";
        File.WriteAllText(Path.Combine(da, pkg), "abc");
        File.WriteAllText(Path.Combine(db, pkg), "abd");
        var la = await PackageDigest.RawAsync(Path.Combine(da, pkg), pkg, "package list -a failed", default);
        var lb = await PackageDigest.RawAsync(Path.Combine(db, pkg), pkg, "package list -a failed", default);
        var diff = await PackageDigest.CompareAsync(1, new Dictionary<string, PackageListing> { [pkg] = la }, new Dictionary<string, PackageListing> { [pkg] = lb },
            _ => Task.FromResult(da), _ => Task.FromResult(db), default);
        Assert.Equal("compared as raw bytes: package list -a failed", Assert.Single(diff.Files).Note);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Metadata_differences_are_shown_line_by_line()
    {
        var entries = PackageDigest.ParseContents(ListA)!;
        var info = ListA.Split("bin ")[0];
        var la = new PackageListing(PackageDigest.Metadata(info), entries, false);
        var lb = new PackageListing(PackageDigest.Metadata(info.Replace("0.8.3-1", "0.8.3-2") + "\trequires: lib:libgcc_s\n"), entries, false);
        const string pkg = "xxhash-0.8.3-1-arm64.hpkg";
        var diff = await PackageDigest.CompareAsync(1, new Dictionary<string, PackageListing> { [pkg] = la }, new Dictionary<string, PackageListing> { [pkg] = lb },
            _ => throw new InvalidOperationException("no file bytes differ"), _ => throw new InvalidOperationException("no file bytes differ"), default);
        var f = Assert.Single(diff.Files);
        Assert.Equal((".package-info", "metadata lines differ", 2), (f.Path, f.Note, f.RunCount));
        Assert.Equal([new ByteRun(3, "version: 0.8.3-1", "version: 0.8.3-2"), new ByteRun(5, "", "requires: lib:libgcc_s")], f.Runs);
        Assert.False(f.TimestampLike);
        Assert.False(diff.TimestampLike);
    }

    [Fact]
    public void Metadata_drops_the_packager_which_names_the_building_client()
    {
        var info = ListA.Split("bin ")[0];
        Assert.Equal(PackageDigest.Metadata(info), PackageDigest.Metadata(info.Replace("Builder vm1", "Builder box50")));
        Assert.DoesNotContain("packager", PackageDigest.Metadata(info));
        Assert.NotEqual(PackageDigest.Metadata(info), PackageDigest.Metadata(info.Replace("0.8.3-1", "0.8.3-2")));
    }

    /// <summary>Real packages made with <c>package create</c>: the digest ignores file times and nothing else.</summary>
    [HaikuToolsFact]
    public async Task Digest_of_real_packages_ignores_times_and_catches_content_mode_file_and_metadata_changes()
    {
        var tools = new HaikuTools(HaikuToolsFactAttribute.ToolsDir);
        var work = Directory.CreateTempSubdirectory("digest-").FullName;
        var n = 0;
        async Task<(string Digest, PackageListing Listing, string Dir, string File)> Make(Action<string>? change = null, string summary = "Test", DateTime? mtime = null, string packager = "test", string description = "Test package")
        {
            var src = Path.Combine(work, $"src{++n}");
            Directory.CreateDirectory(Path.Combine(src, "bin"));
            Directory.CreateDirectory(Path.Combine(src, "lib"));
            File.WriteAllText(Path.Combine(src, "bin", "hi"), "hello\n");
            File.SetUnixFileMode(Path.Combine(src, "bin", "hi"), (UnixFileMode)0b111_101_101);
            File.CreateSymbolicLink(Path.Combine(src, "lib", "link"), "../bin/hi");
            change?.Invoke(src);
            foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(f, mtime ?? new DateTime(2026, 1, 1));
            var info = Path.Combine(work, $"info{n}");
            File.WriteAllText(info, $$"""
                name testpkg
                version 1.0-1
                architecture arm64
                summary "{{summary}}"
                description "{{description}}"
                packager "{{packager}} <test@example.invalid>"
                vendor "Haiku Project"
                copyrights "2026 test"
                licenses "MIT"
                provides { testpkg = 1.0 }
                requires { haiku }
                """);
            var hpkg = Path.Combine(work, $"testpkg{n}.hpkg");
            Assert.NotNull(await tools.TryRunAsync("package", ["create", "-q", "-C", src, "-i", info, hpkg], default));
            var dir = Path.Combine(work, $"x{n}");
            var l = await PackageDigest.ListAsync(tools, hpkg, "testpkg-1.0-1-arm64.hpkg", dir, default);
            Assert.False(l.Raw);
            return (PackageDigest.Hash(l), l, dir, hpkg);
        }

        var a = await Make();
        var later = await Make(mtime: new DateTime(2026, 6, 6, 12, 0, 0));
        Assert.NotEqual(await File.ReadAllBytesAsync(a.File), await File.ReadAllBytesAsync(later.File)); // the hpkgs differ...
        Assert.Equal(a.Digest, later.Digest);                                                           // ...their content does not
        Assert.Contains(a.Listing.Entries, e => e.Path == "lib/link" && e.Record.Contains("-> ../bin/hi"));
        var otherClient = await Make(packager: "RenkuPorts Builder box50");
        Assert.Equal(a.Digest, otherClient.Digest); // the packager names the building client, so it is not content
        Assert.DoesNotContain(a.Listing.Entries, e => e.Path == ".PackageInfo");

        // a multi-line description (as binutils, coreutils, bison, diffutils and ca_root_certificates have) made these raw
        const string paragraphs = "Test package.\n\nIt has a second paragraph:\n- and a list.";
        var multi = await Make(description: paragraphs);
        Assert.Equal(multi.Digest, (await Make(description: paragraphs, mtime: new DateTime(2026, 6, 6, 12, 0, 0))).Digest);
        Assert.Contains("- and a list.", multi.Listing.Metadata);
        Assert.NotEqual(multi.Digest, (await Make(description: paragraphs + "!")).Digest);

        var bytes = await Make(src => File.WriteAllText(Path.Combine(src, "bin", "hi"), "hellp\n"));
        var mode = await Make(src => File.SetUnixFileMode(Path.Combine(src, "bin", "hi"), (UnixFileMode)0b110_100_100));
        var extra = await Make(src => File.WriteAllText(Path.Combine(src, "bin", "more"), "x"));
        var meta = await Make(summary: "Other");
        Assert.Equal(5, new[] { a.Digest, bytes.Digest, mode.Digest, extra.Digest, meta.Digest }.Distinct().Count());

        var pkg = "testpkg-1.0-1-arm64.hpkg";
        var diff = await PackageDigest.CompareAsync(1, new Dictionary<string, PackageListing> { [pkg] = a.Listing }, new Dictionary<string, PackageListing> { [pkg] = bytes.Listing },
            _ => Task.FromResult(a.Dir), _ => Task.FromResult(bytes.Dir), default);
        var f = Assert.Single(diff.Files);
        Assert.Equal(("bin/hi", 1), (f.Path, f.Runs.Count));
        Assert.False(diff.TimestampLike);
        Directory.Delete(work, true);
    }
}
