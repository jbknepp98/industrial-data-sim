using System.Text.Json;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Tests;

/// <summary>
/// FLOWSIM_READER_SECRET_HINT: where Connect specs say the reader password is kept. The spec
/// once named ~/flow-data-simulator/config/postgres.env, which is not where the Mini keeps it
/// (found in the 2026-12-18 live run). A usable hint is used as given; anything else falls back
/// to the neutral default, and the reason never repeats the hint.
/// </summary>
public class ReaderSecretHintTests
{
    [Fact]
    public void AnUnsetOrBlankHintUsesTheNeutralDefault()
    {
        Assert.Equal(ReaderSecretHint.Default, ReaderSecretHint.Resolve(null));
        Assert.Equal(ReaderSecretHint.Default, ReaderSecretHint.Resolve("   "));
        Assert.DoesNotContain("~/", ReaderSecretHint.Default);
        Assert.Contains("FLOWSIM_READER_PASSWORD", ReaderSecretHint.Default);
    }

    [Fact]
    public void AUsableHintIsTrimmedAndUsed()
    {
        Assert.Equal("~/plant-simulator/config/postgres.env", ReaderSecretHint.Resolve("  ~/plant-simulator/config/postgres.env "));
        Assert.Null(ReaderSecretHint.Problem("~/plant-simulator/config/postgres.env", "s3cret-reader"));
    }

    [Theory]
    [InlineData("line one\nline two", "single line")]
    [InlineData("a | b", "'|'")]
    public void AnUnusableHintFallsBackWithAReasonThatDoesNotRepeatIt(string hint, string reason)
    {
        Assert.Equal(ReaderSecretHint.Default, ReaderSecretHint.Resolve(hint));
        string problem = ReaderSecretHint.Problem(hint, null)!;
        Assert.Contains(reason, problem);
        Assert.DoesNotContain(hint, problem);
    }

    [Fact]
    public void AHintThatIsTooLongOrHoldsThePasswordIsNotUsed()
    {
        string tooLong = new('x', ReaderSecretHint.MaxLength + 1);
        Assert.Equal(ReaderSecretHint.Default, ReaderSecretHint.Resolve(tooLong));
        Assert.Contains($"{ReaderSecretHint.MaxLength}", ReaderSecretHint.Problem(tooLong, null));

        const string password = "Rd-7f2c9a1e";
        string leaky = $"the password is {password}";
        Assert.Equal(ReaderSecretHint.Default, ReaderSecretHint.Resolve(leaky, password));
        string problem = ReaderSecretHint.Problem(leaky, password)!;
        Assert.Contains("reader password", problem);
        Assert.DoesNotContain(password, problem);
    }

    [Fact]
    public void The20SpecUsesTheHintInBothFormats()
    {
        var model = PlantCertificationTests.Model([]);
        string json = JsonSerializer.Serialize(PlantConnectSpec.Json(model, "the vault entry flowsim-reader"));
        Assert.Contains("See the vault entry flowsim-reader. Never copy the password into specs or tickets.", json);
        Assert.Contains("| Password | In the vault entry flowsim-reader. Never paste it into specs or tickets. |", PlantConnectSpec.Markdown(model, "the vault entry flowsim-reader"));
        Assert.Contains($"| Password | In {ReaderSecretHint.Default}.", PlantConnectSpec.Markdown(model));
        Assert.DoesNotContain("flow-data-simulator/config", PlantConnectSpec.Markdown(model));
    }
}
