using System.Net;
using System.Net.Http.Json;
using Azure.Storage.Blobs.Specialized;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RenkuPorts.Server.Data;
using RenkuPorts.Server.Services;

namespace RenkuPorts.Server.Tests;

/// <summary>Build priorities: the dependency graph, recipe evaluation, the claim order and the admin endpoints.</summary>
public partial class ApiTests
{
    private record PrioRecipeView(int Id, string PortName, string Version, int? Priority, int? Dependents, bool? Outstanding, DateTime? PinnedAt = null);

    private static EvaluatedRecipe R(string port, string version, string archs, string? provides = null, string? build = null, string? requires = null, Dictionary<string, string>? more = null)
    {
        var a = new Dictionary<string, string> { ["ARCHITECTURES"] = archs, ["PROVIDES"] = provides ?? $"{port} = {version}" };
        if (build is not null) a["BUILD_REQUIRES"] = build;
        if (requires is not null) a["REQUIRES"] = requires;
        foreach (var (k, v) in more ?? []) a[k] = v;
        return new(port, version, $"cat/{port}/{port}-{version}.recipe", a);
    }

    [Fact]
    public void Priority_counts_outstanding_dependents_directly_and_transitively()
    {
        var recipes = new[]
        {
            R("lib", "1.0", "all", "lib = 1.0\nlib:libz = 1.0", requires: "haiku",
                more: new() { ["PROVIDES_devel"] = "lib_devel = 1.0\ndevel:libz = 1.0", ["REQUIRES_devel"] = "lib == 1.0 base" }),
            R("a", "1", "arm64", build: "haiku_devel\ndevel:libz >= 1\ncmd:nothing_provides_this"),
            R("b", "1", "all", build: "devel:libz"),
            R("mid", "1", "all", build: "devel:libz"),
            R("top", "1", "all", build: "mid"),                       // lib only through mid (outstanding): counts
            R("built", "1", "all", build: "devel:libz"),              // published
            R("over", "1", "all", build: "built"),                    // lib only through built: does not count
            R("wrap", "1", "all", "wrap = 1", requires: "lib:libz"),  // runtime-requires lib
            R("user", "1", "all", build: "wrap"),                     // installing wrap needs lib: direct
            R("x", "1", "all", build: "y\ndevel:libz"),
            R("y", "1", "all", build: "x"),                           // cycle x <-> y
            R("brk", "1", "all !arm64", build: "devel:libz"),
            R("uns", "1", "x86_64", build: "devel:libz"),
            R("unt", "1", "?arm64", build: "devel:libz"),
            // A newer untested recipe loses to the stable one, which is the one that needs lib.
            R("pick", "1.0", "arm64", build: "devel:libz"),
            R("pick", "2.0", "?arm64"),
        };
        var res = PriorityGraph.Compute(recipes, "arm64", new HashSet<string> { "built" }).ToDictionary(r => r.PortName);

        // Direct: a, b, mid, user (via wrap's REQUIRES), x, pick; built is published. Transitive adds top and y, not over.
        Assert.Equal(6, res["lib"].Dependents);
        Assert.Equal(8, res["lib"].Priority);
        Assert.Equal((1, 1), (res["mid"].Priority, res["mid"].Dependents));
        Assert.Equal((1, 1), (res["x"].Priority, res["y"].Priority));
        Assert.Equal((1, 1), (res["built"].Priority, res["built"].Dependents)); // over still needs built itself
        Assert.False(res["built"].Outstanding);
        Assert.False(res["brk"].Outstanding);
        Assert.False(res["uns"].Outstanding);
        Assert.False(res["unt"].Outstanding);
        Assert.True(res["pick"].Outstanding);
        Assert.Equal("cat/pick/pick-1.0.recipe", res["pick"].RecipePath);
        Assert.Equal(1, res["wrap"].Priority);
    }

    [Fact]
    public void Provider_choice_prefers_a_published_port()
    {
        // haikuwebkit on arm64: cmd:llvm_ar comes from llvm12..llvm23; only llvm12 is published.
        var recipes = new[]
        {
            R("llvm12", "12.0.1", "all", "llvm12 = 12.0.1\ncmd:llvm_ar = 12.0.1"),
            R("llvm23", "23.1.0", "all", "llvm23 = 23.1.0\ncmd:llvm_ar = 23.1.0"),
            R("haikuwebkit", "1", "all", more: new() { ["BUILD_PREREQUIRES"] = "cmd:llvm_ar" }),
        };
        Assert.Equal(["llvm12"], PriorityGraph.Compute(recipes, "arm64", new HashSet<string> { "llvm12" }).Single(r => r.PortName == "haikuwebkit").Needs);
        Assert.Equal(["llvm23"], PriorityGraph.Compute(recipes, "arm64", new HashSet<string>()).Single(r => r.PortName == "haikuwebkit").Needs);
    }

    [Fact]
    public void Packages_are_the_names_the_recipe_declares()
    {
        // glib2-2.90.1 builds gobject_introspection (another version, another name) as subpackages.
        var recipes = new[]
        {
            R("glib2", "2.90.1", "all", more: new()
            {
                ["PROVIDES_devel"] = "glib2_devel = 2.90.1",
                ["PROVIDES_gi"] = "gobject_introspection = 1.86.0", ["PACKAGE_NAME_gi"] = "gobject_introspection",
                ["PROVIDES_gi_devel"] = "gobject_introspection_devel = 1.86.0", ["PACKAGE_NAME_gi_devel"] = "gobject_introspection_devel",
                ["PROVIDES_debuginfo"] = "glib2_debuginfo = 2.90.1",
            }),
            R("zlib", "1.3.2", "all"),
        };
        var res = PriorityGraph.Compute(recipes, "arm64", new HashSet<string>()).ToDictionary(r => r.PortName);
        Assert.Equal(["glib2", "glib2_debuginfo", "glib2_devel", "gobject_introspection", "gobject_introspection_devel"], res["glib2"].Packages);
        Assert.Equal(["zlib"], res["zlib"].Packages);
    }

    [Fact]
    public void Recipe_choice_prefers_stable_over_newer_arch_untested()
    {
        var recipes = new[] { R("gcc", "13.3.0", "all !x86_gcc2"), R("gcc", "15.3.0", "all ?arm64") };
        Assert.Equal("cat/gcc/gcc-13.3.0.recipe", PriorityGraph.Compute(recipes, "arm64", new HashSet<string>()).Single().RecipePath);
        Assert.Equal("cat/gcc/gcc-15.3.0.recipe", PriorityGraph.Compute(recipes, "x86_64", new HashSet<string>()).Single().RecipePath);
    }

    [Fact]
    public void Status_and_entities_follow_haikuporter()
    {
        Assert.Equal("broken", PriorityGraph.Status("all !arm64", "arm64"));
        Assert.Equal("stable", PriorityGraph.Status("x86_64 arm64", "arm64"));
        Assert.Equal("untested", PriorityGraph.Status("?all", "arm64"));
        Assert.Equal("unsupported", PriorityGraph.Status("x86_64", "arm64"));
        Assert.Equal("untested", PriorityGraph.Status("all !x86_gcc2 !riscv64 ?arm64", "arm64"));
        Assert.Equal("stable", PriorityGraph.Status("all !x86_gcc2 !riscv64 ?arm64", "x86_64"));
        Assert.Equal("broken", PriorityGraph.Status("all !x86_gcc2 !riscv64 ?arm64", "riscv64"));
        Assert.Equal("stable", PriorityGraph.Status("all", "arm64"));
        Assert.Equal("stable", PriorityGraph.Status("arm64 ?all", "arm64"));
        Assert.Equal(["lib:libz", "cmd:python3.10", "foo"], PriorityGraph.Entities("\tlib:libz >= 1 # comment\n\n# only comment\n  cmd:python3.10\n\"Foo\" <2"));
    }

    /// <summary>Unmodified recipes from the ports tree (RealRecipes/), evaluated with bash as HaikuPorter would.</summary>
    [Fact]
    public async Task Real_recipes_evaluate_like_haikuporter()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "RealRecipes");
        (string, string, string)[] recipes =
        [
            ("zlib", "1.3.2", "sys-libs/zlib/zlib-1.3.2.recipe"), ("libpng16", "1.6.59", "media-libs/libpng/libpng16-1.6.59.recipe"),
            ("brotli", "1.2.1", "app-arch/brotli/brotli-1.2.1.recipe"), ("chrpath", "0.16", "app-admin/chrpath/chrpath-0.16.recipe"),
        ];
        var (evaluated, cache, ran) = await RecipeEvaluator.EvaluateAsync(root, recipes, "arm64", new Dictionary<string, EvalCacheEntry>(), NullLogger.Instance, default);
        Assert.Equal(4, ran);
        var zlib = evaluated.Single(r => r.PortName == "zlib").Attrs;
        Assert.Equal(["zlib", "lib:libz"], PriorityGraph.Entities(zlib["PROVIDES"])); // $secondaryArchSuffix expanded to ""
        Assert.Contains("lib:libz = 1.3.2 compat >= 1", zlib["PROVIDES"]);           // ${libVersion%%.*}
        Assert.Equal(["zlib_devel", "devel:libz"], PriorityGraph.Entities(zlib["PROVIDES_devel"]));
        // brotli builds its python sub-packages in a loop with eval; 3.14 gets a PACKAGE_NAME with a dot.
        var brotli = evaluated.Single(r => r.PortName == "brotli").Attrs;
        Assert.Equal("brotli_python3.14", brotli["PACKAGE_NAME_python314"]);
        Assert.Contains("brotli_python310", PriorityGraph.Entities(brotli["PROVIDES_python310"]));

        var res = PriorityGraph.Compute(evaluated, "arm64", new HashSet<string>()).ToDictionary(r => r.PortName);
        Assert.Equal((1, 1), (res["zlib"].Priority, res["zlib"].Dependents)); // libpng16 build-requires devel:libz
        Assert.True(res["chrpath"].Outstanding);                               // "all !x86_gcc2"
        Assert.Equal("broken", PriorityGraph.Status(evaluated.Single(r => r.PortName == "chrpath").Attrs["ARCHITECTURES"], "x86_gcc2"));

        // Unchanged files come from the cache.
        var again = await RecipeEvaluator.EvaluateAsync(root, recipes, "arm64", cache, NullLogger.Instance, default);
        Assert.Equal(0, again.Evaluated);
        Assert.Equal(evaluated.Select(r => r.Attrs.Count), again.Recipes.Select(r => r.Attrs.Count));
    }

    private async Task SetPriorityAsync(string port, int priority, bool outstanding = true, string platform = "arm64") => await app.WithDbAsync(async db =>
    {
        var recipe = await db.Recipes.Where(r => r.PortName == port).OrderByDescending(r => r.Id).FirstAsync();
        db.PortPriorities.Add(new PortPriority { Platform = platform, PortName = port, RecipeId = recipe.Id, Priority = priority, Dependents = priority, Outstanding = outstanding, ComputedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task Claim_takes_the_highest_priority_then_the_oldest()
    {
        var admin = await app.SignedInAsync();
        var (_, client) = await app.BuildClientAsync(admin);
        await QueueAsync(admin, "zlib");      // oldest, no priority row: 0
        await QueueAsync(admin, "openexr30"); // priority 2
        await QueueAsync(admin, "foo");       // priority 2, younger
        await QueueAsync(admin, "foo", "x86"); // other platform; its priority row there must not matter
        await SetPriorityAsync("openexr30", 2);
        await SetPriorityAsync("foo", 2);
        await SetPriorityAsync("zlib", 50, platform: "x86");

        Assert.Equal(["openexr30", "foo", "zlib"], [(await ClaimAsync(client)).PortName, (await ClaimAsync(client)).PortName, (await ClaimAsync(client)).PortName]);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/client/jobs/next", null)).StatusCode);
    }

    [Fact]
    public async Task Claim_takes_only_the_listed_ports()
    {
        var admin = await app.SignedInAsync();
        var (_, client) = await app.BuildClientAsync(admin);
        await QueueAsync(admin, "openexr30");
        await QueueAsync(admin, "zlib");
        await QueueAsync(admin, "foo");
        await SetPriorityAsync("openexr30", 9);
        await SetPriorityAsync("foo", 2);
        Task<HttpResponseMessage> Next(object body) => client.PostAsJsonAsync("/api/client/jobs/next", body);
        static async Task<string> Port(HttpResponseMessage res) => (await res.Content.ReadFromJsonAsync<ClaimedJob>())!.PortName;

        Assert.Equal(HttpStatusCode.NoContent, (await Next(new { ports = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Next(new { ports = new[] { "nosuchport", "zlib') OR 1=1 --" } })).StatusCode);
        // The claim order holds within the list: foo (2) before zlib (0), and openexr30 (9) is left alone.
        var listed = new { ports = new[] { "zlib", "foo" } };
        Assert.Equal("foo", await Port(await Next(listed)));
        Assert.Equal("zlib", await Port(await Next(listed)));
        Assert.Equal(HttpStatusCode.NoContent, (await Next(listed)).StatusCode);
        Assert.Equal("openexr30", (await ClaimAsync(client)).PortName);
    }

    /// <summary>No filter: what the Haiku and Linux clients send (empty text/plain), an empty JSON body, and a missing or null ports field.</summary>
    [Theory]
    [InlineData("", "text/plain")]
    [InlineData("", "application/json")]
    [InlineData("{}", "application/json")]
    [InlineData("{\"ports\":null}", "application/json")]
    public async Task Claim_without_ports_takes_any_port(string body, string type)
    {
        var admin = await app.SignedInAsync();
        var (_, client) = await app.BuildClientAsync(admin);
        await QueueAsync(admin, "zlib");
        await QueueAsync(admin, "foo");
        await SetPriorityAsync("foo", 2);

        var res = await client.PostAsync("/api/client/jobs/next", new StringContent(body, null, type));
        Assert.Equal("foo", (await res.Content.ReadFromJsonAsync<ClaimedJob>())!.PortName);
    }

    [Fact]
    public async Task Claim_rejects_invalid_ports()
    {
        var admin = await app.SignedInAsync();
        var (_, client) = await app.BuildClientAsync(admin);
        await QueueAsync(admin, "zlib");
        async Task<HttpStatusCode> Next(string body) => (await client.PostAsync("/api/client/jobs/next", new StringContent(body))).StatusCode;
        static string Ports(params string?[] ports) => System.Text.Json.JsonSerializer.Serialize(new { ports });

        foreach (var body in new[] { "zlib", "[\"zlib\"]", "{\"ports\":\"zlib\"}", "{\"ports\":[1]}", Ports("zlib", null), Ports("zlib", " "),
            Ports(new string('a', 201)), Ports([.. Enumerable.Repeat("zlib", 5001)]) })
            Assert.Equal(HttpStatusCode.BadRequest, await Next(body));
        // At the limits, and as text/plain: still a filter.
        Assert.Equal(HttpStatusCode.NoContent, await Next(Ports([.. Enumerable.Repeat(new string('a', 200), 5000)])));
        Assert.Equal(HttpStatusCode.OK, await Next(Ports("zlib")));
    }

    [Fact]
    public async Task Claim_skips_jobs_whose_dependencies_are_not_published()
    {
        var admin = await app.SignedInAsync();
        var (_, client) = await app.BuildClientAsync(admin);
        var foo = await QueueAsync(admin, "foo"); // needs zlib, not published yet
        await SetPriorityAsync("foo", 9);
        await app.WithDbAsync(async db =>
        {
            db.PortDependencies.Add(new PortDependency { Platform = "arm64", PortName = "foo", DependsOn = "zlib" });
            await db.SaveChangesAsync();
        });

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/client/jobs/next", null)).StatusCode);
        Assert.Null(Assert.Single((await ClientJobsAsync(client, "?status=Queued")).Items).QueuePosition);

        // zlib published: foo is claimable and has a queue position.
        await QueueAsync(admin, "zlib");
        await BuildTwiceAsync(admin, client, (Hpkg("zlib"), [3]));
        Assert.Equal(1, Assert.Single((await ClientJobsAsync(client, "?status=Queued")).Items).QueuePosition);
        Assert.Equal(foo.Id, (await ClaimAsync(client)).JobId);
    }

    [Fact]
    public async Task Queue_top_n_queues_the_highest_outstanding_ports_not_yet_built_or_queued()
    {
        var admin = await app.SignedInAsync();
        await SetPriorityAsync("zlib", 7);
        await SetPriorityAsync("foo", 3);
        await SetPriorityAsync("openexr30", 9, outstanding: false);

        var recipes = (await admin.GetFromJsonAsync<PageView<PrioRecipeView>>("/api/recipes?platform=arm64&sort=priority"))!.Items;
        Assert.Equal(("openexr30", 9, false), (recipes[0].PortName, recipes[0].Priority, recipes[0].Outstanding));
        Assert.Equal(("zlib", 7, 7), (recipes[1].PortName, recipes[1].Priority, recipes[1].Dependents));
        Assert.Null((await admin.GetFromJsonAsync<PageView<PrioRecipeView>>("/api/recipes?search=zlib"))!.Items[0].Priority);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/recipes?sort=priority")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/recipes?platform=m68k")).StatusCode);

        var first = (await (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 1 })).Content.ReadFromJsonAsync<List<JobView>>())!;
        Assert.Equal([("zlib", "1.3.2", "arm64")], first.Select(j => (j.PortName, j.Version, j.Platform)));

        // zlib built and published: of the rest only foo is outstanding.
        var (_, client) = await app.BuildClientAsync(admin);
        await BuildTwiceAsync(admin, client, (Hpkg("zlib"), [3]));
        var rest = (await (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 5 })).Content.ReadFromJsonAsync<List<JobView>>())!;
        Assert.Equal(["foo"], rest.Select(j => j.PortName));
        Assert.Empty((await (await admin.PostAsync("/api/priorities/arm64/queue-top", JsonContent.Create(new { }))).Content.ReadFromJsonAsync<List<JobView>>())!);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 201 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/priorities/m68k/queue-top", new { count = 1 })).StatusCode);
    }

    [Fact]
    public async Task Queue_top_n_skips_ports_whose_dependencies_are_not_published()
    {
        var admin = await app.SignedInAsync();
        await SetPriorityAsync("foo", 9);       // needs zlib, not published yet
        await SetPriorityAsync("openexr30", 5); // no dependency rows: ready
        await SetPriorityAsync("zlib", 6);
        await app.WithDbAsync(async db =>
        {
            db.PortDependencies.Add(new PortDependency { Platform = "arm64", PortName = "foo", DependsOn = "zlib" });
            await db.SaveChangesAsync();
        });

        var first = (await (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 5 })).Content.ReadFromJsonAsync<List<JobView>>())!;
        Assert.Equal(["zlib", "openexr30"], first.Select(j => j.PortName));

        // zlib (claimed first, higher priority) published: foo is ready now.
        var (_, client) = await app.BuildClientAsync(admin);
        await BuildTwiceAsync(admin, client, (Hpkg("zlib"), [3]));
        var rest = (await (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 5 })).Content.ReadFromJsonAsync<List<JobView>>())!;
        Assert.Equal(["foo"], rest.Select(j => j.PortName));
    }

    [Fact]
    public async Task Queue_top_n_is_a_conflict_before_priorities_are_calculated()
    {
        var admin = await app.SignedInAsync();
        await SetPriorityAsync("zlib", 7, platform: "x86"); // another platform's rows do not count
        var res = await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 1 });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("sync recipes", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 0 })).StatusCode);
    }

    [Fact]
    public async Task Priority_endpoints_are_admin_only()
    {
        var builder = await app.BuilderAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await builder.GetAsync("/api/priorities")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await builder.PostAsync("/api/priorities/recompute", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await builder.PostAsJsonAsync("/api/priorities/arm64/queue-top", new { count = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await builder.GetAsync("/api/recipes?platform=arm64&sort=priority")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await builder.PutAsync("/api/priorities/arm64/zlib/pin", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await builder.DeleteAsync("/api/priorities/arm64/zlib/pin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync("/api/priorities")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await (await app.SignedInAsync()).PostAsync("/api/priorities/recompute", null)).StatusCode);
    }

    [Fact]
    public async Task Pinned_ports_come_first_newest_pin_first_and_stay_pinned_across_a_recompute()
    {
        var admin = await app.SignedInAsync();
        var (_, client) = await app.BuildClientAsync(admin);
        var zlib = await QueueAsync(admin, "zlib");
        var exr = await QueueAsync(admin, "openexr30");
        var foo = await QueueAsync(admin, "foo");
        await SetPriorityAsync("openexr30", 9);
        await SetPriorityAsync("foo", 5);
        await SetPriorityAsync("zlib", 1);
        async Task<List<long>> Order() => (await ClientJobsAsync(client, "?status=Queued")).Items.OrderBy(j => j.QueuePosition).Select(j => j.Id).ToList();
        Task<HttpResponseMessage> Pin(string port, string platform = "arm64") => admin.PutAsync($"/api/priorities/{platform}/{port}/pin", null);
        Assert.Equal([exr.Id, foo.Id, zlib.Id], await Order());

        Assert.Equal(HttpStatusCode.NoContent, (await Pin("zlib")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Pin("foo")).StatusCode);
        Assert.Equal([foo.Id, zlib.Id, exr.Id], await Order());
        Assert.Equal(HttpStatusCode.NoContent, (await Pin("zlib")).StatusCode); // pinning again moves it to the top
        Assert.Equal([zlib.Id, foo.Id, exr.Id], await Order());
        var recipes = (await admin.GetFromJsonAsync<PageView<PrioRecipeView>>("/api/recipes?platform=arm64&sort=priority"))!.Items;
        Assert.Equal(["zlib", "foo", "openexr30"], recipes.Select(r => r.PortName).Distinct().Take(3));
        Assert.NotNull(recipes[0].PinnedAt);
        Assert.Null(recipes.First(r => r.PortName == "openexr30").PinnedAt);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/priorities/arm64/foo/pin")).StatusCode);
        Assert.Equal([zlib.Id, exr.Id, foo.Id], await Order());

        Assert.Equal(HttpStatusCode.NotFound, (await Pin("nosuchport")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/api/priorities/arm64/nosuchport/pin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Pin("zlib", "m68k")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Pin("zlib", "x86")).StatusCode); // no priorities computed there

        // A recompute rewrites zlib's row but keeps the pin.
        Assert.True(await app.Services.GetRequiredService<PriorityComputer>().ComputeAsync(default));
        Assert.NotNull((await admin.GetFromJsonAsync<PageView<PrioRecipeView>>("/api/recipes?platform=arm64&search=zlib"))!.Items[0].PinnedAt);
        Assert.Equal(zlib.Id, (await Order())[0]);
        Assert.Equal("zlib", (await ClaimAsync(client)).PortName);
    }

    private record PrioJobView(long Id, int? Priority, DateTime? PinnedAt);

    [Fact]
    public async Task Admin_job_list_is_pinned_first_then_highest_priority_then_newest()
    {
        var admin = await app.SignedInAsync();
        var zlib = await QueueAsync(admin, "zlib");          // priority 1, pinned
        var exr = await QueueAsync(admin, "openexr30");      // priority 9
        var foo = await QueueAsync(admin, "foo");            // priority 5
        var fooX86 = await QueueAsync(admin, "foo", "x86");  // no row on x86: 0
        var zlibX86 = await QueueAsync(admin, "zlib", "x86"); // 0, newer
        await SetPriorityAsync("zlib", 1);
        await SetPriorityAsync("openexr30", 9);
        await SetPriorityAsync("foo", 5);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsync("/api/priorities/arm64/zlib/pin", null)).StatusCode);

        var items = (await admin.GetFromJsonAsync<PageView<PrioJobView>>("/api/jobs"))!.Items;
        Assert.Equal([zlib.Id, exr.Id, foo.Id, zlibX86.Id, fooX86.Id], items.Select(j => j.Id));
        Assert.Equal([1, 9, 5, 0, 0], items.Select(j => j.Priority));
        Assert.Equal([true, false, false, false, false], items.Select(j => j.PinnedAt is not null));
        // Paging follows the same order.
        Assert.Equal([exr.Id], (await admin.GetFromJsonAsync<PageView<PrioJobView>>("/api/jobs?page=2&pageSize=1"))!.Items.Select(j => j.Id));
    }

    [Fact]
    public async Task Computer_evaluates_the_tree_and_stores_priorities_per_platform()
    {
        // The factory's tree: make foo (newest 1.10) build-require zlib on arm64 only.
        File.WriteAllText(Path.Combine(app.PortsTree, "sys-libs/zlib/zlib-1.3.2.recipe"), "ARCHITECTURES=\"all\"\nPROVIDES_devel=\"devel:libz$secondaryArchSuffix\"\n");
        File.WriteAllText(Path.Combine(app.PortsTree, "dev-libs/foo/foo-1.10.recipe"),
            "ARCHITECTURES=\"all\"\nif [ \"$targetArchitecture\" = arm64 ]; then BUILD_REQUIRES=\"devel:libz\"; fi\n");
        var computer = app.Services.GetRequiredService<PriorityComputer>();
        Assert.True(await computer.ComputeAsync(default));

        var admin = await app.SignedInAsync();
        var arm = (await admin.GetFromJsonAsync<PageView<PrioRecipeView>>("/api/recipes?platform=arm64&sort=priority"))!.Items;
        Assert.Equal(("zlib", 1, true), (arm[0].PortName, arm[0].Priority, arm[0].Outstanding));
        var x86 = (await admin.GetFromJsonAsync<PageView<PrioRecipeView>>("/api/recipes?platform=x86_64&search=zlib"))!.Items;
        Assert.Equal(0, x86[0].Priority);
        var status = await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/priorities");
        Assert.All(status.GetProperty("platforms").EnumerateArray(), p => Assert.NotEqual(System.Text.Json.JsonValueKind.Null, p.GetProperty("computedAt").ValueKind));
        Assert.True((await Blobs.GetBlobClient("priorities/arm64/eval.json").ExistsAsync()).Value);

        // Another holder of the lease: this computation does not run.
        var lease = Blobs.GetBlobClient("priorities/lock").GetBlobLeaseClient();
        await lease.AcquireAsync(TimeSpan.FromSeconds(15));
        try { Assert.False(await computer.ComputeAsync(default)); }
        finally { await lease.ReleaseAsync(); }
    }

    [Fact]
    public async Task Recompute_after_a_recipe_change_writes_only_the_changed_dependency_edges()
    {
        string Recipe(string dir, string file) => Path.Combine(app.PortsTree, dir, file);
        async Task<List<(string, string, string)>> Edges()
        {
            List<(string, string, string)> edges = [];
            await app.WithDbAsync(async db => edges = (await db.PortDependencies.ToListAsync()).Select(d => (d.Platform, d.PortName, d.DependsOn)).Order().ToList());
            return edges;
        }
        var computer = app.Services.GetRequiredService<PriorityComputer>();
        File.WriteAllText(Recipe("sys-libs/zlib", "zlib-1.3.2.recipe"), "ARCHITECTURES=\"all\"\nPROVIDES_devel=\"devel:libz$secondaryArchSuffix\"\n");
        try
        {
            // First: foo and openexr30 build-require zlib on arm64.
            File.WriteAllText(Recipe("dev-libs/foo", "foo-1.10.recipe"), "ARCHITECTURES=\"all\"\nif [ \"$targetArchitecture\" = arm64 ]; then BUILD_REQUIRES=\"devel:libz\"; fi\n");
            File.WriteAllText(Recipe("media-libs/openexr", "openexr30-3.0.5.recipe"), "ARCHITECTURES=\"all\"\nif [ \"$targetArchitecture\" = arm64 ]; then BUILD_REQUIRES=\"devel:libz\"; fi\n");
            Assert.True(await computer.ComputeAsync(default));
            Assert.Equal([("arm64", "foo", "zlib"), ("arm64", "openexr30", "zlib")], await Edges());

            // Then: foo drops zlib and provides devel:libfoo, which openexr30 now also needs; openexr30 -> zlib is unchanged.
            File.WriteAllText(Recipe("dev-libs/foo", "foo-1.10.recipe"), "ARCHITECTURES=\"all\"\nPROVIDES_devel=\"devel:libfoo\"\n");
            File.WriteAllText(Recipe("media-libs/openexr", "openexr30-3.0.5.recipe"), "ARCHITECTURES=\"all\"\nif [ \"$targetArchitecture\" = arm64 ]; then BUILD_REQUIRES=\"devel:libz\n devel:libfoo\"; fi\n");
            Assert.True(await computer.ComputeAsync(default));
            Assert.Equal([("arm64", "openexr30", "foo"), ("arm64", "openexr30", "zlib")], await Edges());
        }
        finally { File.WriteAllText(Recipe("media-libs/openexr", "openexr30-3.0.5.recipe"), "SUMMARY=\"test\"\n"); }
    }

    [Fact]
    public async Task Recompute_stores_each_platforms_declared_package_names_and_drops_the_ones_gone()
    {
        var zlib = Path.Combine(app.PortsTree, "sys-libs/zlib/zlib-1.3.2.recipe");
        async Task<List<(string, string)>> Packages(string port)
        {
            List<(string, string)> rows = [];
            await app.WithDbAsync(async db => rows = (await db.PortPackages.Where(p => p.PortName == port && (p.Platform == "arm64" || p.Platform == "x86_64")).ToListAsync())
                .Select(p => (p.Platform, p.PackageName)).Order().ToList());
            return rows;
        }
        var computer = app.Services.GetRequiredService<PriorityComputer>();
        try
        {
            // Evaluated with bash: a renamed subpackage on arm64 only, and defineDebugInfoPackage.
            File.WriteAllText(zlib, "ARCHITECTURES=\"all\"\ndefineDebugInfoPackage zlib$secondaryArchSuffix\n"
                + "if [ \"$targetArchitecture\" = arm64 ]; then PROVIDES_gi=\"gobject_introspection = 1.86.0\"; PACKAGE_NAME_gi=\"gobject_introspection$secondaryArchSuffix\"; fi\n");
            Assert.True(await computer.ComputeAsync(default));
            Assert.Equal([("arm64", "gobject_introspection"), ("arm64", "zlib"), ("arm64", "zlib_debuginfo"), ("x86_64", "zlib"), ("x86_64", "zlib_debuginfo")],
                await Packages("zlib"));

            File.WriteAllText(zlib, "ARCHITECTURES=\"all\"\n");
            Assert.True(await computer.ComputeAsync(default));
            Assert.Equal([("arm64", "zlib"), ("x86_64", "zlib")], await Packages("zlib"));
        }
        finally { File.WriteAllText(zlib, "SUMMARY=\"test\"\n"); }
    }
}
