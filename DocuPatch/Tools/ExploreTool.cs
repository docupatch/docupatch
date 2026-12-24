using System.ComponentModel;
using System.Text.Json;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Views;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace DocuPatch.Tools;

/// <summary>
/// MCP Tool: explore
/// Read document structure with multiple view options.
/// </summary>
[McpServerToolType]
public class ExploreTool
{
    private readonly ILogger<ExploreTool> _logger;
    private readonly DocumentReader _reader;
    private readonly DocumentCache _cache;
    private readonly OutlineView _outlineView;
    private readonly TargetsView _targetsView;
    private readonly SectionView _sectionView;
    private readonly FullView _fullView;
    private readonly StylesView _stylesView;
    private readonly ListsView _listsView;
    private readonly TablesView _tablesView;
    private readonly LinksView _linksView;
    private readonly DocuPatchOptions _options;
    private readonly DocumentOperationCoordinator _operationCoordinator;

    public ExploreTool(
        ILogger<ExploreTool> logger, 
        DocumentReader reader,
        DocumentCache cache,
        OutlineView outlineView,
        TargetsView targetsView,
        SectionView sectionView,
        FullView fullView,
        StylesView stylesView,
        ListsView listsView,
        TablesView tablesView,
        LinksView linksView,
        DocuPatchOptions options,
        DocumentOperationCoordinator operationCoordinator)
    {
        _logger = logger;
        _reader = reader;
        _cache = cache;
        _outlineView = outlineView;
        _targetsView = targetsView;
        _sectionView = sectionView;
        _fullView = fullView;
        _stylesView = stylesView;
        _listsView = listsView;
        _tablesView = tablesView;
        _linksView = linksView;
        _options = options;
        _operationCoordinator = operationCoordinator;
    }

    /// <summary>
    /// Explore a Word document structure.
    /// </summary>
    /// <param name="source">Path to the DOCX file</param>
    /// <param name="view">View type: outline (default), targets, section, styles, or full</param>
    /// <param name="target">For section/styles view: the element/style ID to show details for</param>
    /// <param name="targets">For section view: multiple element IDs to show (reduces round-trips)</param>
    /// <returns>Markdown representation of the document structure</returns>
    [McpServerTool(Name = "explore")]
    [Description(@"Explore Word document structure without modifying the source file.
Views: outline (default), targets, section, styles, lists, tables, links, full, changes (pending tracked changes).
Documents with pending changes are shown as if all were accepted; edit them with trackChanges: true.
Use 'help(command=""explore"")' for details on each view and how to use them.")]
    public string Explore(
        [Description("Path to the DOCX file")] string source,
        [Description("View: outline (default), targets, section, styles, lists, tables, links, or full")] string? view = "outline",
        [Description("Element ID to drill into (section, full, tables, lists, links views) or style name (styles view); not used by outline or targets")] string? target = null,
        [Description("Multiple element IDs (array): for section view, or row IDs to show in tables view")] string[]? targets = null,
        [Description("Force reload from disk, clearing any cached state (use if encountering errors)")] bool refresh = false,
        [Description("For lists view: include unused numbering definitions (default: false)")] bool includeUnused = false,
        [Description("For full view: 1-based page when the output is split into pages (default: 1)")] int? page = null,
        [Description("For tables view with target: 0-based row index or range to show, e.g. \"10-20\"")] string? rows = null,
        [Description("For tables view: show only rows whose text contains this (case-insensitive)")] string? match = null,
        [Description("For tables view: one line per row with each cell's paragraph IDs and text")] bool compact = false)
    {
        return _operationCoordinator.Execute(
            () => ExploreCore(source, view, target, targets, refresh, includeUnused, page, rows, match, compact));
    }

    private string ExploreCore(
        string source,
        string? view,
        string? target,
        string[]? targets,
        bool refresh,
        bool includeUnused,
        int? page,
        string? rows = null,
        string? match = null,
        bool compact = false)
    {
        try
        {
            _logger.LogInformation("[STAGE] Explore.Start: source={Source}, view={View}, target={Target}, refresh={Refresh}", 
                source, view ?? "outline", target ?? "none", refresh);

            // Validate inputs
            if (string.IsNullOrWhiteSpace(source))
            {
                throw new InvalidCommandException("Source path is required");
            }
            FillTool.RequireValidPath(source, "source");

            // Clear cache if refresh requested
            if (refresh)
            {
                _logger.LogInformation("[STAGE] Explore.Refresh: invalidating cache for {Source}", source);
                _cache.Invalidate(source);
            }

            // Load document
            _logger.LogInformation("[STAGE] Explore.LoadDocument: loading {Source}", source);
            var structure = _reader.Load(source, DocumentAccessMode.ReadOnly);
            _logger.LogInformation("[STAGE] Explore.LoadDocument: complete, {Count} elements", structure.AllElements.Count);

            // Select view
            var viewType = (view?.ToLowerInvariant() ?? "outline") switch
            {
                "outline" => ViewType.Outline,
                "targets" => ViewType.Targets,
                "section" => ViewType.Section,
                "styles" => ViewType.Styles,
                "lists" => ViewType.Lists,
                "tables" => ViewType.Tables,
                "links" => ViewType.Links,
                "full" => ViewType.Full,
                "changes" => ViewType.Changes,
                _ => throw new InvalidCommandException(
                    $"Unknown view type: '{view}'",
                    null,
                    FindSimilarView(view),
                    new[] { "outline", "targets", "section", "styles", "lists", "tables", "links", "full", "changes" })
            };

            if (page is < 1)
            {
                throw new InvalidCommandException("page must be 1 or greater");
            }

            ValidateViewParameters(viewType, target, targets, includeUnused, page);
            var rowFilter = ParseRowFilter(viewType, target, targets, rows, match, compact);

            // Validate section view has target(s)
            if (viewType == ViewType.Section && string.IsNullOrWhiteSpace(target) && (targets == null || targets.Length == 0))
            {
                throw new InvalidCommandException(
                    "Section view requires a 'target' or 'targets' parameter",
                    "Provide the ID(s) of the element(s) to show");
            }

            // Render view
            _logger.LogInformation("[STAGE] Explore.RenderView: rendering {View}", viewType);
            string output = viewType switch
            {
                ViewType.Outline => _outlineView.Render(structure),
                ViewType.Targets => _targetsView.Render(structure),
                ViewType.Section => RenderSectionView(structure, target, targets),
                ViewType.Styles => _stylesView.Render(structure, target),
                ViewType.Lists => _listsView.Render(structure, target, includeUnused),
                ViewType.Tables => _tablesView.Render(structure, target, rowFilter),
                ViewType.Links => _linksView.Render(structure, target),
                ViewType.Full => _fullView.Render(structure, target, page),
                ViewType.Changes => ChangesView.Render(structure),
                _ => throw new InvalidOperationException($"Unhandled view type: {viewType}")
            };
            if (viewType != ViewType.Changes) output = AddReadOnlyNotice(output, structure);
            _logger.LogInformation("[STAGE] Explore.RenderView: complete, {Length} chars output", output.Length);;

            _logger.LogInformation("[STAGE] Explore.Complete: {ElementCount} elements, view: {View}", 
                structure.AllElements.Count, viewType);
            return output;
        }
        catch (DocuPatchException ex)
        {
            _logger.LogWarning("Explore failed: [{ErrorCode}] {Error}", ex.ErrorCode, ex.Message);
            return ErrorFormatter.Format(ex);
        }
        catch (Exception ex) when (FileLockedException.From(ex, source) is { } locked)
        {
            _logger.LogWarning("Explore failed: [FILE_LOCKED] {Error}", locked.Message);
            return ErrorFormatter.Format(locked);
        }
        catch (UnauthorizedAccessException ex)
        {
            var denied = FillTool.AccessDenied(ex, "Check that the document can be read. Nothing was changed.");
            _logger.LogWarning("Explore failed: [ACCESS_DENIED] {Error}", denied.Message);
            return ErrorFormatter.Format(denied);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during explore");
            return ErrorFormatter.Format(ex);
        }
    }

    private string AddReadOnlyNotice(string output, DocumentStructure structure)
    {
        if (!_options.ReadOnly && !structure.RequiresReadOnly)
        {
            return output;
        }

        var notice = new System.Text.StringBuilder();
        notice.AppendLine(_options.ReadOnly ? "⚠ READ-ONLY" : "⚠ READ-ONLY unless you edit with trackChanges: true");

        if (_options.ReadOnly)
        {
            notice.AppendLine("DocuPatch is running in global read-only mode; edit requests are disabled.");
        }

        if (structure.TrackChangesEnabled)
        {
            notice.AppendLine("Track Changes is enabled in this document, so DocuPatch edits it only with trackChanges: true.");
        }

        if (structure.HasTrackedRevisions)
        {
            var kinds = string.Join(", ", structure.TrackedRevisionKinds.OrderBy(kind => kind, StringComparer.Ordinal));
            notice.AppendLine($"Tracked revisions were found ({kinds}). Content is shown as a current/final view (all changes accepted): insertions and moved-to content are included; deletions and moved-from content are omitted, deleted rows and cells are removed, and paragraphs whose mark was deleted are joined to the following paragraph.");
            notice.AppendLine("Use view=\"changes\" to list the pending changes, and accept_changes or reject_changes to resolve them.");
        }

        notice.AppendLine();
        notice.Append(output);
        return notice.ToString();
    }

    /// <summary>
    /// Rejects parameters the selected view does not use, instead of silently ignoring them.
    /// </summary>
    private static void ValidateViewParameters(ViewType viewType, string? target, string[]? targets, bool includeUnused, int? page)
    {
        var name = viewType.ToString().ToLowerInvariant();

        if (page != null && viewType != ViewType.Full)
        {
            throw new InvalidCommandException(
                $"'page' applies only to view=\"full\"; the {name} view is not paged",
                "Remove 'page', or use view=\"full\" to read a long document page by page");
        }

        if (page != null && !string.IsNullOrWhiteSpace(target))
        {
            throw new InvalidCommandException(
                "'page' cannot be combined with 'target': the full view of one element is not paged",
                "Remove 'page' to see the element's details, or remove 'target' to page through the document");
        }

        if (!string.IsNullOrWhiteSpace(target) && viewType is ViewType.Outline or ViewType.Targets)
        {
            throw new InvalidCommandException(
                $"'target' is not used by the {name} view",
                "Remove 'target', or use view=\"section\" (or \"full\") with target=ID to drill into one element");
        }

        if (targets is { Length: > 0 } && viewType is not (ViewType.Section or ViewType.Tables))
        {
            throw new InvalidCommandException(
                $"'targets' applies only to view=\"section\" and view=\"tables\"; the {name} view does not use it",
                "Use view=\"section\" with targets=[...], or pass a single 'target'");
        }

        if (targets is { Length: > 0 } && !string.IsNullOrWhiteSpace(target))
        {
            throw new InvalidCommandException(
                "Use either 'target' or 'targets', not both",
                "Put every ID in 'targets'");
        }

        if (includeUnused && viewType != ViewType.Lists)
        {
            throw new InvalidCommandException(
                $"'includeUnused' applies only to view=\"lists\"; the {name} view does not use it",
                "Remove 'includeUnused', or use view=\"lists\"");
        }
    }

    /// <summary>
    /// The tables-view row filter from rows/match/targets/compact, or null when none is given. They apply
    /// only to the tables view; a row range needs a single table (target).
    /// </summary>
    private static TablesView.RowFilter? ParseRowFilter(ViewType viewType, string? target, string[]? targets,
        string? rows, string? match, bool compact)
    {
        var tableOnly = new List<string>();
        if (rows != null) tableOnly.Add("rows");
        if (match != null) tableOnly.Add("match");
        if (compact) tableOnly.Add("compact");
        if (viewType != ViewType.Tables)
        {
            if (tableOnly.Count > 0)
                throw new InvalidCommandException(
                    $"'{tableOnly[0]}' applies only to view=\"tables\"; the {viewType.ToString().ToLowerInvariant()} view does not use it",
                    $"Remove '{tableOnly[0]}', or use view=\"tables\"");
            return null;
        }

        int? from = null, to = null;
        if (rows != null)
        {
            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidCommandException("'rows' needs 'target': row indexes count within one table",
                    "Pass target=ROW_ID (any row of the table) with rows=\"10-20\"");
            var parts = rows.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(parts[0], out var start) || start < 0 ||
                (parts.Length == 2 && (!int.TryParse(parts[1], out var end) || end < start)))
                throw new InvalidCommandException($"Invalid rows '{rows}'",
                    "Use a 0-based row index (\"5\") or an inclusive range (\"10-20\")");
            from = start;
            to = parts.Length == 2 ? int.Parse(parts[1]) : start;
        }
        if (match != null && string.IsNullOrWhiteSpace(match))
            throw new InvalidCommandException("'match' must be non-empty text");

        var filter = new TablesView.RowFilter(targets is { Length: > 0 } ? targets : null, from, to, match, compact);
        return filter.IsEmpty ? null : filter;
    }

    /// <summary>
    /// Renders section view for single or multiple targets.
    /// </summary>
    private string RenderSectionView(Models.DocumentStructure structure, string? target, string[]? targets)
    {
        // If multiple targets provided, render each (sharing one set of list/indent resolvers)
        if (targets != null && targets.Length > 0)
        {
            return _sectionView.RenderMany(structure, targets);
        }
        
        // Single target
        return _sectionView.Render(structure, target!);
    }

    /// <summary>
    /// Finds a similar view name using simple string matching.
    /// </summary>
    private static string? FindSimilarView(string? view)
    {
        if (string.IsNullOrEmpty(view)) return null;
        
        var validViews = new[] { "outline", "targets", "section", "styles", "lists", "tables", "links", "full" };
        foreach (var v in validViews)
        {
            if (v.StartsWith(view, StringComparison.OrdinalIgnoreCase) ||
                view.StartsWith(v, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }
        return null;
    }
}

/// <summary>
/// View type enumeration.
/// </summary>
public enum ViewType
{
    Outline,
    Targets,
    Section,
    Styles,
    Lists,
    Tables,
    Links,
    Full,
    Changes
}
