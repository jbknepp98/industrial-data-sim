// flow-data-simulator-web: the interview page and in-container plant hosting.
//
// Environment (configuration is environment variables only, like the CLI):
//   FLOWSIM_PG_CONNECTION      flow_data_sim connection string (required)
//   TIMEBASE_PULSE_URL, TIMEBASE_CLIENT_ID, TIMEBASE_CLIENT_SECRET, TIMEBASE_CA_BUNDLE
//                              the Pulse client: Gage for the interview, Historian for plant tags
//   TIMEBASE_BASE_URL, TIMEBASE_AUDIENCE, TIMEBASE_PROFILE
//                              Historian for plant tags (see HistorianConnection)
//   TIMEBASE_DATASET           optional: only for plants approved before each plant got its own Dataset
//   FLOWSIM_GAGE_MODEL         Gage handle, default anthropic/claude
//   FLOWSIM_STORYLINES         storyline folder, default ./storylines next to the program
//   FLOWSIM_WEB_URLS           listen address, default http://127.0.0.1:8480
//   FLOWSIM_WEB_ALLOWED_HOSTS  accepted Host names, default localhost;127.0.0.1;[::1]
//   FLOWSIM_READER_SECRET_HINT where Connect specs say the reader password is kept (never the
//                              password), default "the deployment's private Postgres env file"
// Secrets are never logged or echoed.
//
// `flow-data-simulator-web healthcheck` asks the running page for /api/health
// (the image's Docker health check) and exits 0 when it answers.
using IndustrialDataSim.Interview;
using IndustrialDataSim.Runtime;
using IndustrialDataSim.Web;

string? Setting(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : null;

if (args is ["healthcheck"]) return await WebHealthProbe.Run(Setting("FLOWSIM_WEB_URLS"), Console.Error);

var log = new JsonLog(Console.Out);
// The hint says where the reader password is kept; an unusable one is replaced by the neutral default
// and reported once (the reason only, never the value, which might hold the secret).
string? configuredHint = Setting(IndustrialDataSim.Core.Plant.ReaderSecretHint.Variable);
if (configuredHint is not null && IndustrialDataSim.Core.Plant.ReaderSecretHint.Problem(configuredHint.Trim(), Setting("FLOWSIM_READER_PASSWORD")) is { } hintProblem)
    log.Write("web.reader_hint_ignored", null, new { code = "web.reader_hint_ignored", message = $"FLOWSIM_READER_SECRET_HINT is not used because {hintProblem}. Connect specs say \"{IndustrialDataSim.Core.Plant.ReaderSecretHint.Default}\" instead; set it to one line that names where the password is kept, such as a file path." });
string? connection = Setting("FLOWSIM_PG_CONNECTION");
if (connection is null)
{
    log.Write("web.missing_setting", null, new { code = "web.database_unconfigured", message = "Set FLOWSIM_PG_CONNECTION to the flow_data_sim connection string (for example in the private env file passed with --env-file). Interviews and plants are stored there." });
    return 2;
}

string libraryFolder = Setting("FLOWSIM_STORYLINES") ?? Path.Combine(AppContext.BaseDirectory, "storylines");
var (library, libraryErrors) = InterviewLibrary.Load(libraryFolder);
if (library is null)
{
    foreach (var error in libraryErrors) log.Write("web.library_invalid", null, new { code = error.Code, path = error.Path, message = error.Message });
    return 3;
}
string template;
try { template = File.ReadAllText(Path.Combine(libraryFolder, "demo-guide.md")); }
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    log.Write("web.library_invalid", null, new { code = "web.demo_guide_unreadable", message = "Could not read demo-guide.md in the storyline folder. Check that the folder is complete and readable." });
    return 3;
}

// One Gage client for the process, created on first use so a missing Pulse
// setting is reported by the Gage check and the page banner, not at startup.
GageClient? gage = null;
var gageLock = new object();
GageClient Gage()
{
    lock (gageLock) return gage ??= new GageClient(GageSettings.FromEnvironment());
}

using var interviews = new PostgresInterviewStore(connection);
using var plants = new PlantStore(connection);
using var registry = new PostgresWebPlantRegistry(connection);
using var designs = new PostgresDesignStore(connection);
var services = new WebServices
{
    Library = library,
    Interviews = interviews,
    Designs = designs,
    Plants = plants,
    Registry = registry,
    Model = () => new GageInterviewModel(Gage()),
    Gage = new GageHealth(stop => Gage().Check(stop), Setting("FLOWSIM_GAGE_MODEL") ?? GageSettings.DefaultModel),
    Historian = _ => new HistorianClient(HistorianConnection.FromEnvironment()),
    Datasets = new HistorianPlantDatasets(() => new HistorianClient(HistorianConnection.FromEnvironment())),
    HistorianReader = () => new HistorianClient(HistorianConnection.FromEnvironment()),
    Dataset = Setting("TIMEBASE_DATASET"),
    Log = log,
    DemoGuideTemplate = template,
    ReaderSecretHint = IndustrialDataSim.Core.Plant.ReaderSecretHint.FromEnvironment()
};
var options = new WebOptions
{
    Urls = Setting("FLOWSIM_WEB_URLS") ?? new WebOptions().Urls,
    AllowedHosts = Setting("FLOWSIM_WEB_ALLOWED_HOSTS") ?? new WebOptions().AllowedHosts
};

var app = WebApp.Build(options, services);
await app.RunAsync();
gage?.Dispose();
return 0;
