using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using DocuPatch.Engine;
using DocuPatch.Tools;
using DocuPatch.Views;
using DocuPatch.Commands;
using DocuPatch.Import;

namespace DocuPatch;

/// <summary>
/// DocuPatch MCP Server
/// A surgical DOCX editor with four tools: explore, help, edit, and template.
/// 
/// Usage:
///   MCP mode:    dotnet run --project DocuPatch
///   Direct mode: dotnet run --project DocuPatch -- --direct
///   Read-only:   dotnet run --project DocuPatch -- --read-only
/// 
/// See DEV_TESTING.md for direct mode documentation.
/// </summary>
public class Program
{
    /// <summary>The release version, without the source commit the SDK appends after "+".</summary>
    internal static string ProductVersion =>
        (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Program).Assembly)?
            .InformationalVersion ?? "unknown").Split('+')[0];

    private static readonly HashSet<string> Options =
        ["--read-only", "-r", "--direct", "-d", "--json-output", "-j", "--help", "-h", "--version"];

    /// <summary>
    /// The first argument DocuPatch does not know, or null. Host settings such as
    /// "--Logging:LogLevel:Default=Debug" (a colon in the name) pass through to the .NET host.
    /// </summary>
    internal static string? UnknownOption(IEnumerable<string> args) =>
        args.FirstOrDefault(arg => !Options.Contains(arg) && !(arg.StartsWith("--") && arg.Split('=')[0].Contains(':')));

    internal static string UsageText => $"""
        DocuPatch {ProductVersion} - structured Word document editing for AI agents

        Usage: DocuPatch [options]

        Without --direct, runs as an MCP server on standard input and output.

        Options:
          -r, --read-only     Refuse every edit; exploring still works
          -d, --direct        Read one JSON request per line from standard input
          -j, --json-output   With --direct, return structured edit results
          -h, --help          Show this help
              --version       Show the version

        Example: echo '{"{"}"tool":"help"{"}"}' | DocuPatch --direct
        Documentation: https://github.com/docupatch/docupatch
        """;

    public static async Task Main(string[] args)
    {
        // Command values use '.' decimals and output must not depend on the host's regional settings.
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.Out.WriteLine(UsageText);
            return;
        }
        if (args.Contains("--version"))
        {
            Console.Out.WriteLine(ProductVersion);
            return;
        }

        // A mistyped --read-only must not start an editing server, so options are never ignored.
        if (UnknownOption(args) is { } unknown)
        {
            Console.Error.WriteLine($"Unknown option: {unknown}. Run DocuPatch --help for the options.");
            Environment.ExitCode = 2;
            return;
        }

        var readOnly = args.Contains("--read-only") || args.Contains("-r");

        // Check for --direct flag (after -- separator)
        if (args.Contains("--direct") || args.Contains("-d"))
        {
            var jsonOutput = args.Contains("--json-output") || args.Contains("-j");
            await RunDirectMode(jsonOutput, readOnly);
            return;
        }

        // Production MCP mode
        var hostArgs = args
            .Where(arg => arg != "--read-only" && arg != "-r")
            .ToArray();
        await RunMcpServer(hostArgs, readOnly);
    }

    /// <summary>
    /// Normal MCP server mode - communicates via stdio with MCP protocol.
    /// </summary>
    private static async Task RunMcpServer(string[] args, bool readOnly)
    {
        // This stdio server does not consume live appsettings. The generic host's
        // default reload watcher recursively watches the entire working tree on
        // Linux, exhausting inotify when several MCP instances share a large cwd.
        var builder = Host.CreateApplicationBuilder(
            args.Append("--hostBuilder:reloadConfigOnChange=false").ToArray());

        // Configure logging to stderr only (stdout is MCP transport)
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        ConfigureServices(builder.Services, readOnly);

        // Register MCP server with tools
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools(StrictArgumentsTool.FromAssembly(typeof(Program).Assembly));

        var host = builder.Build();
        await host.RunAsync();
    }

    /// <summary>
    /// Direct mode: Bypass MCP protocol for direct tool invocation.
    /// 
    /// - Reads JSON commands from stdin (one per line)
    /// - Writes JSON responses to stdout
    /// - Debug logging enabled by default (to stderr)
    /// - Cache preserved between commands for ID stability
    /// - Empty line or EOF exits
    /// - Use --json-output for structured JSON edit results (for GUI API)
    /// 
    /// Cross-platform usage:
    ///   echo '{"tool":"help"}' | dotnet run --project DocuPatch -- --direct
    ///   echo '{"tool":"edit",...}' | dotnet run --project DocuPatch -- --direct --json-output
    ///   echo '{"tool":"template","params":{"action":"inspect","source":"t.docx"}}' | dotnet run --project DocuPatch -- --direct
    ///   echo '{"tool":"template","params":{"action":"fill","source":"t.docx","data_file":"d.json","output":"out.docx"}}' | dotnet run --project DocuPatch -- --direct
    ///   echo '{"tool":"fill","params":{"source":"t.docx","data_file":"d.json","output":"out.docx"}}' | dotnet run --project DocuPatch -- --direct   (alias for template fill)
    /// </summary>
    private static async Task RunDirectMode(bool jsonOutput = false, bool readOnly = false)
    {
        using var services = BuildDirectServices(readOnly);
        var logger = services.GetRequiredService<ILogger<Program>>();
        var runner = services.GetRequiredService<DirectRunner>();
        
        // Enable JSON output mode for edit tool
        runner.JsonOutputMode = jsonOutput;
        if (jsonOutput)
        {
            logger.LogDebug("JSON output mode enabled for edit results");
        }

        if (readOnly)
        {
            logger.LogInformation("DocuPatch is running in read-only mode; edit requests are disabled");
        }

        logger.LogDebug("Direct mode started. Send JSON commands, one per line. Empty line or EOF to exit.");

        using var reader = new StreamReader(Console.OpenStandardInput());
        // Console.Out encodes with the console's code page (CP437 or Windows-1252 on Windows), which
        // turns "→" into a raw control byte and drops other non-ASCII text, leaving invalid JSON.
        // Requests are read as UTF-8, so responses are written as UTF-8 too.
        using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false))
        {
            AutoFlush = true
        };
        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var jsonBuffer = new System.Text.StringBuilder();
        var scanner = new JsonScanner();

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync();
            }
            catch
            {
                break; // EOF or error
            }

            // EOF = try to process remaining buffer, then exit
            if (line == null)
            {
                if (jsonBuffer.Length > 0)
                {
                    var finalResponse = runner.Execute(jsonBuffer.ToString());
                    output.WriteLine(JsonSerializer.Serialize(finalResponse, jsonOptions));
                }
                break;
            }

            // Skip empty lines when buffer is empty (allows leading/trailing newlines)
            if (string.IsNullOrWhiteSpace(line) && jsonBuffer.Length == 0)
            {
                continue;
            }

            // Accumulate lines
            jsonBuffer.Append(line);

            // Keep accumulating only while the buffer is an unfinished JSON value; a complete or
            // malformed request is answered (the runner reports invalid JSON) and the next line
            // starts a new request, so one bad line never swallows the requests after it.
            scanner.Read(line);
            if (!scanner.Incomplete)
            {
                var response = runner.Execute(jsonBuffer.ToString().Trim());
                output.WriteLine(JsonSerializer.Serialize(response, jsonOptions));
                jsonBuffer.Clear();
                scanner = new JsonScanner();
            }
        }

        logger.LogDebug("Direct mode ended");
    }

    /// <summary>
    /// True only while <paramref name="json"/> is the unfinished start of a JSON object or array:
    /// it opens with '{' or '[' and has unclosed braces, brackets, or a string. Balanced input, a
    /// closing brace or bracket with nothing to close, or input that does not start an object or
    /// array is not incomplete, so it is executed (and rejected if it is not valid JSON).
    /// </summary>
    internal static bool IsIncompleteJson(string json)
    {
        var scanner = new JsonScanner();
        scanner.Read(json);
        return scanner.Incomplete;
    }

    /// <summary>Tracks whether JSON read so far is unfinished, reading each character once however many lines it spans.</summary>
    private sealed class JsonScanner
    {
        private int _braces, _brackets;
        private bool _started, _rejected, _inString, _escaped;

        public bool Incomplete => _started && !_rejected && (_braces > 0 || _brackets > 0 || _inString);

        public void Read(string text)
        {
            foreach (var c in text)
            {
                if (_rejected) return;
                if (!_started)
                {
                    if (char.IsWhiteSpace(c)) continue;
                    _started = true;
                    if (c != '{' && c != '[') { _rejected = true; return; }
                }
                if (_escaped) _escaped = false;
                else if (_inString)
                {
                    if (c == '\\') _escaped = true;
                    else if (c == '"') _inString = false;
                }
                else
                {
                    switch (c)
                    {
                        case '"': _inString = true; break;
                        case '{': _braces++; break;
                        case '}': _braces--; break;
                        case '[': _brackets++; break;
                        case ']': _brackets--; break;
                    }
                    if (_braces < 0 || _brackets < 0) _rejected = true;
                }
            }
        }
    }

    /// <summary>
    /// Builds a ServiceProvider for direct mode with all required services.
    /// Debug logging enabled by default.
    /// </summary>
    internal static ServiceProvider BuildDirectServices(bool readOnly = false)
    {
        var services = new ServiceCollection();

        // Configure logging - Debug by default for direct mode
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddConsole(options =>
            {
                options.LogToStandardErrorThreshold = LogLevel.Trace; // All logs to stderr
            });
        });

        ConfigureServices(services, readOnly);

        // Add DirectRunner
        services.AddTransient<DirectRunner>();
        
        // Register Tools (HelpTool is now required by DirectRunner)
        services.AddTransient<HelpTool>();

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Registers all core DocuPatch services.
    /// Shared between MCP and direct modes.
    /// </summary>
    private static void ConfigureServices(IServiceCollection services, bool readOnly)
    {
        // Core engine services
        services.AddSingleton(new DocuPatchOptions { ReadOnly = readOnly });
        services.AddSingleton<DocumentCache>();
        services.AddSingleton<IdRegistry>();
        services.AddSingleton<DocumentOperationCoordinator>();
        services.AddTransient<DocumentReader>();
        services.AddTransient<DocumentWriter>();
        services.AddTransient<DocumentIdRepairer>();
        services.AddTransient<SafetyGuard>();
        services.AddTransient<CommandExecutor>();
        services.AddTransient<CommandValidator>();
        services.AddTransient<MarkdownImportPlanner>();
        services.AddTransient<TemplateFiller>();

        // Command handlers
        services.AddTransient<ParagraphCommands>();
        services.AddTransient<CopyCommands>();
        services.AddTransient<HeaderFooterCommands>();
        services.AddTransient<ImageCommands>();
        services.AddTransient<FormattingCommands>();
        services.AddTransient<BreakCommands>();
        services.AddTransient<SectionCommands>();
        services.AddTransient<AnnotationCommands>();
        services.AddTransient<FieldCommands>();
        services.AddTransient<DocumentCommands>();

        // Style command handlers (specialized)
        services.AddTransient<Commands.Style.StyleDefinitionCommands>();
        services.AddTransient<Commands.Style.StyleApplicationCommands>();

        // Table command handlers (specialized)
        services.AddTransient<Commands.Table.TableCreationCommands>();
        services.AddTransient<Commands.Table.TableRowCommands>();
        services.AddTransient<Commands.Table.TableColumnCommands>();
        services.AddTransient<Commands.Table.TableCellCommands>();
        services.AddTransient<Commands.Table.TableMergeCommands>();
        services.AddTransient<Commands.Table.TablePropertyCommands>();
        services.AddTransient<Commands.Table.TableCaptionCommands>();
        services.AddTransient<Commands.Table.TableRepairCommands>();

        // List command handlers (specialized)
        services.AddTransient<Commands.List.ListCreationCommands>();
        services.AddTransient<Commands.List.ListModificationCommands>();
        services.AddTransient<Commands.List.ListDefinitionCommands>();
        services.AddTransient<Commands.List.ListCleanupCommands>();

        // Views
        services.AddTransient<OutlineView>();
        services.AddTransient<TargetsView>();
        services.AddTransient<SectionView>();
        services.AddTransient<FullView>();
        services.AddTransient<StylesView>();
        services.AddTransient<ListsView>();
        services.AddTransient<TablesView>();
        services.AddTransient<LinksView>();

        // MCP Tools (also used by DirectRunner)
        services.AddTransient<ExploreTool>();
        services.AddTransient<EditTool>();
        services.AddTransient<HelpTool>();

        // FillTool has no [McpServerToolType]: it is not an MCP tool itself. The MCP and direct "template"
        // tool (TemplateTool, [McpServerToolType]) is built per call with ActivatorUtilities and needs
        // FillTool and DocuPatchOptions registered here; only the direct-mode "fill" alias calls FillTool alone.
        services.AddTransient<FillTool>();
    }
}
