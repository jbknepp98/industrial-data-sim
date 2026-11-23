using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The 2.0 golden guard (3.0 plan, Phase 3): the 2.0 engine's output must stay
/// byte-identical while 3.0 extracts shared plumbing from it. Each case runs a 2.0
/// plant for 7 days and hashes (1) the full change log and (2) every tag on a
/// 10-minute grid. The expected hashes were recorded from the 2.0 engine before any
/// 3.0 change touched it (November 23, 2026, commit 720e46b).
///
/// If a hash changes, a 3.0 change altered 2.0 behavior: undo it. Do not re-record
/// the hashes unless the owner has approved a deliberate 2.0 change (which then needs
/// a new 2.0 engine version and the 2.0 acceptance repeated).
///
/// Numbers are written with 12 significant digits before hashing, so a last-bit
/// difference in a platform's math library (Exp, Log) cannot fail the guard on
/// another operating system, while any real change of behavior still does.
/// </summary>
public class PlantGoldenOutputTests
{
    private static readonly DateTimeOffset Anchor = DateTimeOffset.Parse("2026-11-21T18:00:00Z", CultureInfo.InvariantCulture);
    private static readonly string Examples = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples");
    private static readonly TimeSpan RunLength = TimeSpan.FromDays(7);
    private static readonly TimeSpan TagGrid = TimeSpan.FromMinutes(10);

    /// <summary>Case name → (change-log hash, tag-grid hash), recorded from the unchanged 2.0 engine.</summary>
    private static readonly Dictionary<string, (string Changes, string Tags)> Golden = new(StringComparer.Ordinal)
    {
        ["bluebird-bev"] = ("FBFD39FE00F602BFCF57514ECE66868EF33C66772390E46BADE2775DC842E8D4",
            "7C8F0594B22C8C66B33463A2747DB2591F980FBF28AB9F4C9BB9A626A7C4776D"),
        ["golden-batch-pharma-deviation@pharma-batch"] = ("B4805BB3C336EB27805E8B817AE905811C9E70C91A9A1ADCFB171C9A7099C35E",
            "624C0DC202F8CB8355966535B89C3A683C1A09455DB484B7C24A6E7E9B8A80B0"),
        ["golden-batch-reactor-drift@chemicals-batch"] = ("A917A0D4A3B5796D7E9F22D39F215221CEFD070BD73DAFA8BD63146841432084",
            "338D013D5A54AE35FEF9A709B6B30AD8B505983EA994FE4946598AB11E6A81BB"),
        ["golden-batch-syrup-holds@beverage-syrup-batch"] = ("FB001EBFFE6F8C9BF77B6A5046BBFBA3341A045DEC3D04286F6485B5C2844793",
            "1E07363619E86675CBBE212A2B6D3A2A58F1F4CB3262AF229B10B37C01A4CEFA"),
        ["labeler-jams-late-orders@beverage-2-line"] = ("B7F2451247217952BCDF1722CD8BCEA1BC0AF50C63CAE89596576E05B1598394",
            "7D4FDD5D0722F0AD10DF774B485D968AE9FB1F304D5EE981C67C9D1793846F43"),
        ["labeler-jams-late-orders@beverage-syrup-batch"] = ("62DFB867B9514ACF0396936A37EA22DD249728BE1EC25917927F4495D6BBDB63",
            "1CB03366487D8D3062184F26A55B3084888D972C1EB7D64FF37B82C07D5A67F0"),
        ["quality-hold-traced@beverage-2-line"] = ("26743F7B6E6D4C702E9B4C223C403DE4F5EDAEEFE705C62AB928E2F80750BB83",
            "D65D2E50A9078545455986BEDD784DB53015B1D7682E1212CD4B8DCE4EEE57CD"),
        ["repeat-bearing-failure@beverage-2-line"] = ("BD57917EBED3BD5AA1930A92EE4BF48F03962D83CE0A0575793F3022B92EC5C4",
            "ACFF98CC1FDA1FD9FC9D0F42EF65581C4736B6F2D0A450291B3CD5D9210485A3"),
        ["repeat-bearing-failure@beverage-syrup-batch"] = ("B2C45E4A31E4AFD6CFF49C5711C78FE1512A296627728B6EE38BF990B38408B5",
            "507DF27DFF6BD39BD4D2A20F74D4B8CD96558D8E99DE32056FFF12A5E83F65B4"),
        ["uncertified-operator-run@beverage-2-line"] = ("ECEBEC7E6F52F72D2FCC0422A636B878A1BC6D9107676F57FC54C17ADF9C97E4",
            "D6E97C16252520E32B9183E01DA237A0753F6AFBD10E5BA96DC7CE0CBE63EAE1"),
        ["uncertified-operator-run@chemicals-batch"] = ("B92E003BAABB263B3F902F23DB899CA3DE38FD9E2731D16EF12113F629A8E117",
            "F5D752C2309DD92C94525A573E0159EE03D838A63F404E29D37B7B5702DBCAC7"),
        ["uncertified-technician-closure@beverage-2-line"] = ("85AB9D62CE2F794A7EBBDCBE63A212716BD807263229F3881BDC687BB2FAFF2E",
            "C1C0996D616EC40344938A7600E8BE63972010420D485C1F8786660B327C49FE"),
        ["uncertified-technician-closure@chemicals-batch"] = ("E30301777CDFD3FEC9448E3C319C039D3A7DEF7E48985031A25A52A5F2E816A0",
            "56A32464EABEE5333AE29A382AE22138A1D9C494FAC896996F8F8173E87BFFA9"),
    };

    /// <summary>bluebird-bev.json, plus every available storyline composed alone onto each base it runs on.</summary>
    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string> { "bluebird-bev" };
        foreach (var storyline in PlantStorylineTests.Library().Storylines.Where(s => s.Available))
            foreach (var baseId in storyline.Bases)
                data.Add($"{storyline.Id}@{baseId}");
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TwoPointZeroOutputIsUnchanged(string name)
    {
        var (changes, tags) = Hash(name);
        Assert.True(Golden.TryGetValue(name, out var expected), $"No golden hash recorded for {name}: changes {changes}, tags {tags}.");
        Assert.Equal(expected.Changes, changes);
        Assert.Equal(expected.Tags, tags);
    }

    /// <summary>Builds the case's model, runs it for 7 days and hashes its changes and tag grid.</summary>
    internal static (string Changes, string Tags) Hash(string name)
    {
        var model = Model(name);
        var end = model.StartUtc + RunLength;
        if (model.EndUtc is { } stop && stop < end) end = stop;
        var run = PlantEngine.Run(model, end);
        Assert.True(run.Changes.Count > 100, "The golden run produced almost no changes; the case is not exercising the engine.");
        return (HashChanges(run), HashTags(run));
    }

    private static PlantModel Model(string name)
    {
        string json;
        if (name == "bluebird-bev") json = File.ReadAllText(Path.Combine(Examples, "plants", "bluebird-bev.json"));
        else
        {
            var parts = name.Split('@');
            var storyline = PlantStorylineTests.Library().Find(parts[0])!;
            var composed = PlantStorylines.Compose(parts[1], File.ReadAllText(Path.Combine(Examples, "storylines", "bases", parts[1] + ".json")), [storyline]);
            Assert.True(composed.IsValid, JsonSerializer.Serialize(composed.Errors));
            json = composed.ModelJson!;
        }
        var loaded = PlantModelLoader.Load(json, Anchor);
        Assert.True(loaded.IsValid, JsonSerializer.Serialize(loaded.Errors));
        return loaded.Model!;
    }

    private static string HashChanges(PlantRun run)
    {
        var text = new StringBuilder();
        foreach (var change in run.Changes)
        {
            text.Append(change.Sequence.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(change.Utc.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append('|')
                .Append(change.Table).Append('|').Append(change.Key).Append('|').Append(change.Operation);
            foreach (var (column, value) in change.Columns.OrderBy(c => c.Key, StringComparer.Ordinal))
                text.Append('|').Append(column).Append('=').Append(Canonical(value));
            text.Append('\n');
        }
        return Sha256(text.ToString());
    }

    private static string HashTags(PlantRun run)
    {
        var signals = new PlantSignals(run);
        var text = new StringBuilder();
        foreach (var tag in signals.Tags)
        {
            text.Append(tag.Name).Append(':');
            for (var t = run.StartUtc; t < run.EndUtc; t += TagGrid)
                text.Append(Canonical(signals.ValueAt(tag, t))).Append(',');
            text.Append('\n');
        }
        return Sha256(text.ToString());
    }

    /// <summary>A type-tagged, culture-free text for a column or tag value (numbers to 12 significant digits).</summary>
    private static string Canonical(object? value) => value switch
    {
        null => "null",
        string s => "s:" + s,
        bool b => b ? "true" : "false",
        DateTimeOffset d => "t:" + d.UtcTicks.ToString(CultureInfo.InvariantCulture),
        DateTime d => "t:" + d.Ticks.ToString(CultureInfo.InvariantCulture),
        double d => "n:" + d.ToString("G12", CultureInfo.InvariantCulture),
        float f => "n:" + ((double)f).ToString("G12", CultureInfo.InvariantCulture),
        decimal m => "n:" + ((double)m).ToString("G12", CultureInfo.InvariantCulture),
        int or long or short => "n:" + Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("G12", CultureInfo.InvariantCulture),
        _ => "o:" + JsonSerializer.Serialize(value)
    };

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
