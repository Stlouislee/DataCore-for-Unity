using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AroAro.DataCore.Model;
using AroAro.DataCore.Platform;
using AroAro.DataCore.Tooling;
using AroAro.DataCore.Workspaces;
using Xunit;

namespace DataCore.Tests.Tooling;

/// <summary>Regression tests for the review of PR #194 (10F-01): one per finding that lives in Core.</summary>
public class ContentValidatorReviewTests
{
    private const string Token = "ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij0123";   // fake, GitHub token format (accepted by push protection)
    private const string Credential = "Zq8$hT2vLm9#xR4pWk7N";                                // high entropy, 20 characters

    private static (MountedFileSystem Fs, InMemoryFileSystem Project, InMemoryFileSystem Shipped) Files()
    {
        var project = new InMemoryFileSystem();
        var shipped = new InMemoryFileSystem();
        return (new MountedFileSystem(project).Mount("shipped", shipped, readOnly: true), project, shipped);
    }

    private static IReadOnlyList<PlatformIssue> Check(IFileSystem fs, params ContentItem[] items)
        => ContentValidator.Validate(new ContentSet(items), fs, PlatformValidator.Desktop);

    private static void Ship(InMemoryFileSystem fs, string path, string text) => fs.Write(path, Encoding.UTF8.GetBytes(text));

    // ── #4 secret rules on ordinary game data ──────────────────

    [Fact]
    public void Ordinary_Game_Data_Named_Like_Secrets_Is_Only_A_Warning()
    {
        var (fs, _, shipped) = Files();
        Ship(shipped, "achievements.csv", "id,title,secret\n1,First steps,false\n2,Hidden room,true\n");
        Ship(shipped, "nlp.csv", "token,token_id,auth_token_ttl\nthe,17,3600\ncat,42,3600\n");
        Ship(shipped, "strings.json", "{\"en\":{\"secret_door\":\"You found the secret door!\",\"token\":\"Token\",\"password_hint\":\"Enter your password\"}}");
        var issues = Check(fs, new ContentItem("shipped:/achievements.csv"), new ContentItem("shipped:/nlp.csv"), new ContentItem("shipped:/strings.json"));
        Assert.DoesNotContain(issues, i => i.Severity == PlatformIssueSeverity.Error);
        Assert.Contains(issues, i => i.Kind == "secret" && i.Severity == PlatformIssueSeverity.Warning && i.Message.Contains("column 'secret'"));
    }

    [Fact]
    public void Real_Credentials_In_Data_Are_Errors()
    {
        var (fs, _, shipped) = Files();
        Ship(shipped, "keys.csv", "id,note\n1," + Token + "\n");
        Ship(shipped, "users.csv", "id,api_token\n1," + Credential + "\n");
        var issues = Check(fs, new ContentItem("shipped:/keys.csv"), new ContentItem("shipped:/users.csv"));
        Assert.Contains(issues, i => i.Name == "shipped:/keys.csv" && i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("GitHub token"));
        Assert.Contains(issues, i => i.Name == "shipped:/users.csv" && i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("column 'api_token'"));
        Assert.All(issues, i => Assert.DoesNotContain(Token, i.ToString()));
        Assert.All(issues, i => Assert.DoesNotContain(Credential, i.ToString()));
    }

    [Fact]
    public void Secret_Named_Options_In_Definitions_Stay_Errors()
    {
        var d = new DataDefinitions();
        var c = new ConnectionDefinition { Connector = "http" };
        c.Options["token"] = "x";                                   // short, but definitions never hold secrets
        d.Connections["api"] = c;
        Assert.Single(ContentValidator.ScanSecrets(d), i => i.Severity == PlatformIssueSeverity.Error);
    }

    [Fact]
    public void Items_Can_Allow_Fields_Or_Skip_The_Secret_Rules_With_A_Reason()
    {
        var (fs, _, shipped) = Files();
        Ship(shipped, "users.csv", "id,api_token,note\n1," + Credential + "," + Token + "\n");
        var allowed = Check(fs, new ContentItem("shipped:/users.csv") { AllowFields = new[] { "api_token" } });
        Assert.DoesNotContain(allowed, i => i.Message.Contains("column 'api_token'"));
        Assert.Contains(allowed, i => i.Message.Contains("GitHub token"));               // token formats are not allowed away

        var skipped = Check(fs, new ContentItem("shipped:/users.csv") { IgnoreSecretRules = "test fixtures with fake keys" });
        Assert.DoesNotContain(skipped, i => i.Kind == "secret" && i.Severity != PlatformIssueSeverity.Info);
        Assert.Contains(skipped, i => i.Kind == "secret" && i.Severity == PlatformIssueSeverity.Info && i.Message.Contains("test fixtures with fake keys"));

        var noReason = Check(fs, new ContentItem("shipped:/users.csv") { IgnoreSecretRules = " " });
        Assert.Contains(noReason, i => i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("GitHub"));
        Assert.Contains(noReason, i => i.Severity == PlatformIssueSeverity.Warning && i.Message.Contains("without a reason"));

        var item = ContentItem.FromJson(new ContentItem("shipped:/x") { AllowFields = new[] { "secret" }, IgnoreSecretRules = "why" }.ToJson());
        Assert.Equal(new[] { "secret" }, item.AllowFields);
        Assert.Equal("why", item.IgnoreSecretRules);
    }

    // ── #8 false negatives; binary and large files ─────────────

    [Theory]
    [InlineData("config.xml", "<db user=\"game\" password=\"" + Credential + "\" />")]
    [InlineData("config.yaml", "db:\n  host: example.org\n  password: " + Credential + "\n")]
    [InlineData("config.ini", "[db]\nPassword = '" + Credential + "'\n")]
    [InlineData("app.env", "HOST=example.org\nAPI_KEY=" + Credential + "\n")]
    [InlineData("app2.env", "export SECRET=" + Credential + "\n")]
    public void Secrets_In_Common_Config_Formats_Are_Errors(string file, string text)
    {
        var (fs, _, shipped) = Files();
        Ship(shipped, file, text);
        var issues = Check(fs, new ContentItem("shipped:/" + file));
        Assert.Contains(issues, i => i.Kind == "secret" && i.Severity == PlatformIssueSeverity.Error);
        Assert.All(issues, i => Assert.DoesNotContain(Credential, i.ToString()));
    }

    [Fact]
    public void Numeric_Passwords_Are_Reported()
    {
        var (fs, _, shipped) = Files();
        Ship(shipped, "c.json", "{\"password\": 12345678}");
        Assert.Contains(Check(fs, new ContentItem("shipped:/c.json")), i => i.Kind == "secret" && i.Message.Contains("member 'password'"));
    }

    [Fact]
    public void Binary_And_Large_Files_Say_They_Were_Not_Scanned()
    {
        var (fs, _, shipped) = Files();
        Ship(shipped, "big.csv", "id\n" + string.Join("\n", Enumerable.Range(0, 200)));
        var issues = ContentValidator.Validate(new ContentSet().Add("shipped:/big.csv"), fs, PlatformValidator.Desktop, new ContentValidationOptions { MaxReadBytes = 100 });
        Assert.Contains(issues, i => i.Severity == PlatformIssueSeverity.Info && i.Message.Contains("not scanned for secrets"));
    }

    // ── #3 / #6 items the build would skip ─────────────────────

    [Fact]
    public void Items_The_Build_Cannot_Place_Are_Errors()
    {
        var (fs, project, _) = Files();
        Ship(project, "Assets/Data/a.csv", "id\n1\n");
        Ship(project, "Assets/Data/b.csv", "id\n2\n");
        Assert.Single(Check(fs, new ContentItem("memory:/a.csv", "Assets/Data/a.csv")), i => i.Kind == "location" && i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("'memory'"));
        Assert.Single(Check(fs, new ContentItem("shipped:/", "Assets/Data/a.csv")), i => i.Kind == "location" && i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("root"));
        Assert.Single(Check(fs, new ContentItem("C:/data/a.csv", "Assets/Data/a.csv")), i => i.Kind == "location" && i.Severity == PlatformIssueSeverity.Error);
        Assert.Empty(Check(fs, new ContentItem("shipped:/", "Assets/Data")));                    // a folder at the root: its files ship
    }

    // ── #7 URL secrets ─────────────────────────────────────────

    [Fact]
    public void Url_Secrets_Are_Flagged_On_Every_Target_And_Never_Shown()
    {
        const string pass = "s3cr3tPassW0rd";
        var url = "https://bob:" + pass + "@example.org/data.csv?api_key=" + pass + "&page=2";
        foreach (var t in new[] { PlatformValidator.Desktop, PlatformValidator.Mobile, PlatformValidator.WebGL })
        {
            var issues = ContentValidator.Validate(new ContentSet().Add(url), null, t);
            Assert.Contains(issues, i => i.Kind == "secret" && i.Severity == PlatformIssueSeverity.Error);
            Assert.All(issues, i => Assert.DoesNotContain(pass, i.ToString()));
            Assert.Contains(issues, i => i.Name.Contains("***@example.org") && i.Name.Contains("api_key=***") && i.Name.Contains("page=2"));
        }
        Assert.Empty(ContentValidator.Validate(new ContentSet().Add("https://example.org/data.csv?page=2"), null, PlatformValidator.Desktop));
        Assert.Equal("see ***@h/x?token=***&a=1", ContentValidator.RedactText("see u:p@h/x?token=abc&a=1".Insert(4, "https://")).Replace("https://", ""));
    }

    // ── #9 nullable → required ─────────────────────────────────

    [Fact]
    public void A_Field_Becoming_Required_Is_Reported()
    {
        var published = new DataDefinitions();
        published.Tables["t"] = Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String).Build();
        var current = new DataDefinitions();
        current.Tables["t"] = Schema.Builder().Key("id", DataType.Int32).Add("name", DataType.String, nullable: false).Build();
        var issues = ContentValidator.CheckSchemas(published, current);
        Assert.Contains(issues, i => i.Severity == PlatformIssueSeverity.Error && i.Message.Contains("'name' was optional"));
        Assert.Contains(issues, i => i.Remedy != null && i.Remedy.Contains("require name"));
        Assert.DoesNotContain(ContentValidator.CheckSchemas(published, published), i => i.Severity != PlatformIssueSeverity.Info);
    }

    // ── #11 pack sizes ─────────────────────────────────────────

    [Fact]
    public void Packs_Are_Not_Unpacked_Beyond_The_Read_Limit()
    {
        var (fs, _, shipped) = Files();
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open())) w.Write("{\"format\":\"dcproject\"}");
                using (var w = zip.CreateEntry("datasets/x/rows.jsonl", CompressionLevel.Optimal).Open()) w.Write(new byte[1 << 20], 0, 1 << 20);
            }
            shipped.Write("big.dcpack", ms.ToArray());
        }
        var issues = ContentValidator.Validate(new ContentSet().Add("shipped:/big.dcpack"), fs, PlatformValidator.Desktop, new ContentValidationOptions { MaxReadBytes = 64 * 1024 });
        Assert.Contains(issues, i => i.Message.Contains("not unpacked"));
        Assert.DoesNotContain(issues, i => i.Severity == PlatformIssueSeverity.Error);
    }
}
