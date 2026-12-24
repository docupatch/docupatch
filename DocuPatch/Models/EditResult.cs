namespace DocuPatch.Models;

/// <summary>
/// Classification of the type of change made by a command.
/// Used for change tracking and GUI summary display.
/// </summary>
public enum ChangeType
{
    /// <summary>New element created (paragraph, table, row, list item, etc.)</summary>
    Added,
    /// <summary>Existing element modified (text, formatting, properties)</summary>
    Modified,
    /// <summary>Element removed from document</summary>
    Deleted,
    /// <summary>Element repositioned within document</summary>
    Moved,
    /// <summary>Paragraph style changed (e.g., Normal → Heading 1)</summary>
    StyleChanged
}

/// <summary>
/// Result of a single command execution.
/// </summary>
public class CommandResult
{
    public int Index { get; set; }
    public CommandType CommandType { get; set; }
    public bool Success { get; set; }
    public string? CreatedId { get; set; }
    
    /// <summary>
    /// For commands that create multiple elements (like bullet/numbered lists),
    /// stores all created IDs for easier correlation.
    /// </summary>
    public List<string> CreatedIds { get; } = new();
    
    public string? ModifiedId { get; set; }
    public string? DeletedId { get; set; }
    public string? Details { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public string? Suggestion { get; set; }

    /// <summary>Structured detail from the failure (for example the available IDs or styles).</summary>
    public Dictionary<string, object>? ErrorContext { get; set; }

    /// <summary>
    /// Classification of the change type for GUI summary display.
    /// Automatically derived from CreatedId/ModifiedId/DeletedId if not explicitly set.
    /// </summary>
    public ChangeType? ChangeType { get; set; }
    
    /// <summary>
    /// The type of element affected (paragraph, row, cell, table, style, etc.)
    /// Used in GUI summary grouping.
    /// </summary>
    public string? ElementType { get; set; }
    
    /// <summary>
    /// For edit commands, stores the content before the change.
    /// Used to show before/after diff to help users understand what changed.
    /// </summary>
    public string? Before { get; set; }
    
    /// <summary>
    /// For edit commands, stores the content after the change.
    /// Used to show before/after diff to help users understand what changed.
    /// </summary>
    public string? After { get; set; }
    
    /// <summary>
    /// For style change commands, stores the style before the change.
    /// </summary>
    public string? BeforeStyle { get; set; }
    
    /// <summary>
    /// For style change commands, stores the style after the change.
    /// </summary>
    public string? AfterStyle { get; set; }
    
    /// <summary>
    /// For list commands, tracks the last item's ID to support continue_from: "PREV".
    /// </summary>
    public string? LastListItemId { get; set; }
    
    /// <summary>
    /// For delete commands, specifies what PREV should become after this command.
    /// If null, PREV behavior is unchanged (uses CreatedId if set).
    /// </summary>
    public string? NewPrevId { get; set; }
    
    /// <summary>
    /// If true, this command's CreatedId should not affect PREV.
    /// Used by header/footer commands which create parts but not body content.
    /// </summary>
    public bool DoesNotAffectPrev { get; set; }
    
    /// <summary>
    /// Direction-aware cursor key for sequential add or move operations. When set,
    /// subsequent commands in the same sequence append after the affected element.
    /// </summary>
    public string? InsertionTargetId { get; set; }
}

/// <summary>
/// Result of an entire edit operation.
/// </summary>
public class EditResult
{
    public bool Saved { get; set; }
    public string? OutputPath { get; set; }
    public List<CommandResult> Succeeded { get; } = new();
    public List<CommandResult> Failed { get; } = new();
    public List<string> CreatedIds { get; } = new();
    public int ProtectedElements { get; set; }
    public bool? ProtectedElementsValid { get; set; }
    public bool? PackageIntegrityValid { get; set; }
    private string ValidationMessage =>
        $"Protected-element checks: {ValidationStatus(ProtectedElementsValid)}. " +
        $"Package-integrity checks: {ValidationStatus(PackageIntegrityValid)}. " +
        "Rendered appearance and full OOXML schema conformance are not verified.";
    private static string ValidationStatus(bool? valid) => valid switch
        { true => "passed", false => "failed", null => "not run" };
    public string? DocumentState { get; set; }

    /// <summary>Tracked changes recorded by this edit; null when the edit was not tracked.</summary>
    public int? TrackedChanges { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorSuggestion { get; set; }
    public Dictionary<string, object>? ErrorContext { get; set; }

    /// <summary>
    /// Number of commands in the batch. A batch stops at its first failure, so commands after it
    /// are neither succeeded nor failed; the summary reports them as not run.
    /// </summary>
    public int TotalCommands { get; set; }
    private int Total => Math.Max(TotalCommands, Succeeded.Count + Failed.Count);
    private int NotRun => Total - Succeeded.Count - Failed.Count;

    /// <summary>
    /// Non-fatal conditions the caller must know about, such as a recovery copy of the
    /// previous file that could not be removed after a successful save.
    /// </summary>
    public List<string> Warnings { get; } = new();

    /// <summary>
    /// Renders the result as Markdown for token-efficient output.
    /// Implements output format per REWRITE_PLAN.md section 0.3.
    /// </summary>
    public string ToMarkdown()
    {
        var sb = new System.Text.StringBuilder();

        // Handle top-level errors (e.g., collateral damage)
        if (Error != null)
        {
            sb.AppendLine($"✗ [{ErrorCode ?? "ERROR"}] {Error}");
            if (ErrorSuggestion != null)
                sb.AppendLine($"  → {ErrorSuggestion}");
            AppendContext(sb, ErrorContext, "  ");
            sb.AppendLine();
            sb.AppendLine("No requested edits saved. See the error above for any file recovery instructions.");
            return sb.ToString();
        }

        // Summary line
        var total = Total;
        if (Failed.Count == 0)
        {
            sb.AppendLine($"✓ {Succeeded.Count}/{total} commands applied");
            if (OutputPath != null)
            {
                sb.AppendLine($"  → {OutputPath}");
            }
            if (TrackedChanges is { } tracked)
            {
                sb.AppendLine($"  {tracked} tracked change{(tracked == 1 ? "" : "s")} {(Saved ? "recorded" : "would be recorded")}");
            }
        }
        else
        {
            sb.AppendLine(NotRun > 0
                ? $"✗ {Failed.Count}/{total} commands failed, {NotRun} not run"
                : $"✗ {Failed.Count}/{total} commands failed");
        }

        // Changes section with diffs. If a later command failed, these were rolled
        // back by the atomic-batch policy and are shown only as attempted changes.
        if (Succeeded.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(!Saved && Failed.Count > 0 ? "Rolled back changes (not saved):" : "Changes:");
            foreach (var cmd in Succeeded)
            {
                var changeType = GetChangeTypeLabel(cmd);
                var elementId = cmd.CreatedId ?? cmd.ModifiedId ?? cmd.DeletedId ?? "";
                
                if (cmd.CreatedIds.Count > 1)
                {
                    // Multiple elements created (e.g., list items)
                    sb.AppendLine($"  [{cmd.Index}] ✓ {changeType} [{string.Join(", ", cmd.CreatedIds)}]");
                    // Show first item's content as preview
                    if (cmd.After != null)
                    {
                        sb.AppendLine($"       + {TruncateForDiff(cmd.After)}");
                    }
                    else if (cmd.Details != null)
                    {
                        sb.AppendLine($"       {cmd.Details}");
                    }
                }
                else if (cmd.CreatedId != null)
                {
                    sb.AppendLine($"  [{cmd.Index}] ✓ {changeType} [{cmd.CreatedId}]");
                    if (cmd.After != null)
                    {
                        sb.AppendLine($"       + {TruncateForDiff(cmd.After)}");
                    }
                    else if (cmd.Details != null)
                    {
                        sb.AppendLine($"       {cmd.Details}");
                    }
                }
                else if (cmd.ModifiedId != null)
                {
                    sb.AppendLine($"  [{cmd.Index}] ✓ {changeType} [{cmd.ModifiedId}]");
                    
                    // Style change diff
                    if (cmd.BeforeStyle != null && cmd.AfterStyle != null)
                    {
                        sb.AppendLine($"       style: {cmd.BeforeStyle} → {cmd.AfterStyle}");
                    }
                    // Text content diff
                    else if (cmd.Before != null && cmd.After != null)
                    {
                        sb.AppendLine($"       - {TruncateForDiff(cmd.Before)}");
                        sb.AppendLine($"       + {TruncateForDiff(cmd.After)}");
                    }
                    else if (cmd.Before != null)
                    {
                        sb.AppendLine($"       - {TruncateForDiff(cmd.Before)}");
                    }
                    else if (cmd.After != null)
                    {
                        sb.AppendLine($"       + {TruncateForDiff(cmd.After)}");
                    }
                    // Commands without a diff (e.g. list level edits) report outcomes and warnings in Details
                    else if (cmd.Details != null)
                    {
                        sb.AppendLine($"       {cmd.Details}");
                    }
                }
                else if (cmd.DeletedId != null)
                {
                    sb.AppendLine($"  [{cmd.Index}] ✓ {changeType} [{cmd.DeletedId}]");
                    if (cmd.Before != null)
                    {
                        sb.AppendLine($"       - {TruncateForDiff(cmd.Before)}");
                    }
                    // What else the deletion did ("Deleted row X - deleted 1 comment") follows the dash.
                    if (cmd.Details?.IndexOf(" - ", StringComparison.Ordinal) is >= 0 and var note)
                    {
                        sb.AppendLine($"       {cmd.Details[(note + 3)..]}");
                    }
                }
                else if (cmd.Details != null)
                {
                    sb.AppendLine($"  [{cmd.Index}] ✓ {cmd.Details}");
                }
            }
        }

        // Failures section
        if (Failed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Failed:");
            foreach (var cmd in Failed)
            {
                var errorCode = cmd.ErrorCode != null ? $"[{cmd.ErrorCode}] " : "";
                sb.AppendLine($"  [{cmd.Index}] ✗ {errorCode}{cmd.Error}");
                if (cmd.Suggestion != null)
                {
                    sb.AppendLine($"       → {cmd.Suggestion}");
                }
                AppendContext(sb, cmd.ErrorContext, "       ");
            }

            if (NotRun > 0)
            {
                var firstNotRun = Succeeded.Count + Failed.Count;
                sb.AppendLine(NotRun == 1
                    ? $"  [{firstNotRun}] not run (the batch stops at its first failure)"
                    : $"  [{firstNotRun}]-[{Total - 1}] not run (the batch stops at its first failure)");
            }
        }

        if (Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Warnings:");
            foreach (var warning in Warnings)
            {
                sb.AppendLine($"  ⚠ {warning}");
            }
        }

        // Protected elements
        if (ProtectedElements > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Protected: {ProtectedElements} elements verified unchanged");
        }

        if (ProtectedElementsValid.HasValue || PackageIntegrityValid.HasValue)
        {
            sb.AppendLine();
            sb.AppendLine($"Validation: {ValidationMessage}");
        }

        // Created IDs summary (for use with PREV token)
        if (CreatedIds.Count > 0 && Saved)
        {
            sb.AppendLine();
            sb.AppendLine($"Created IDs: {string.Join(", ", CreatedIds)}");
        }

        // Save status
        if (!Saved && Failed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("No changes saved. Original unchanged.");
        }
        else if (!Saved && Succeeded.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("(dry run - changes not saved)");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Renders an exception's structured context (requested and available IDs, style names, valid
    /// keys, ...) under its error line. Lists show at most 10 entries.
    /// </summary>
    private static void AppendContext(System.Text.StringBuilder sb, Dictionary<string, object>? context, string indent)
    {
        if (context == null) return;
        foreach (var (key, value) in context)
        {
            if (value is string text)
                sb.AppendLine($"{indent}{key}: {text}");
            else if (value is System.Collections.IEnumerable list)
            {
                var items = list.Cast<object?>().Select(item => item?.ToString()).OfType<string>().ToList();
                if (items.Count == 0) continue;
                sb.AppendLine($"{indent}{key}: {string.Join(", ", items.Take(10))}{(items.Count > 10 ? $", ... ({items.Count} total)" : "")}");
            }
            else if (value != null)
                sb.AppendLine($"{indent}{key}: {value}");
        }
    }

    /// <summary>
    /// Gets a human-readable label for the change type.
    /// </summary>
    private static string GetChangeTypeLabel(CommandResult cmd)
    {
        // Use explicit ChangeType if set
        if (cmd.ChangeType.HasValue)
        {
            return cmd.ChangeType.Value switch
            {
                ChangeType.Added => "added",
                ChangeType.Modified => "modified",
                ChangeType.Deleted => "deleted",
                ChangeType.Moved => "moved",
                ChangeType.StyleChanged => "style changed",
                _ => "changed"
            };
        }
        
        // Infer from IDs
        if (cmd.CreatedId != null || cmd.CreatedIds.Count > 0) return "added";
        if (cmd.DeletedId != null) return "deleted";
        if (cmd.BeforeStyle != null && cmd.AfterStyle != null) return "style changed";
        if (cmd.ModifiedId != null) return "modified";
        return "changed";
    }

    /// <summary>
    /// Truncates text for diff display per GUI MVP spec.
    /// ≤80 chars: full text
    /// >80 chars: first 40 + "..." + last 30
    /// </summary>
    private static string TruncateForDiff(string text, int maxLength = 80)
    {
        if (string.IsNullOrEmpty(text)) return "(empty)";
        
        // Normalize whitespace and remove newlines for compact display
        var normalized = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        
        if (normalized.Length <= maxLength) return normalized;
        
        // First 40 + ... + last 30 = 73 chars display
        const int headLength = 40;
        const int tailLength = 30;
        return $"{normalized[..headLength]}...{normalized[^tailLength..]}";
    }

    /// <summary>
    /// Legacy truncation method for backwards compatibility.
    /// </summary>
    private static string TruncateForDisplay(string text, int maxLength)
    {
        return TruncateForDiff(text, maxLength);
    }

    /// <summary>
    /// Renders the result as JSON for machine-readable output.
    /// Used by GUI API for clean parsing without regex.
    /// </summary>
    public object ToJsonObject()
    {
        return new
        {
            success = Error == null && Failed.Count == 0,
            saved = Saved,
            output_path = OutputPath,
            protected_elements = ProtectedElements,
            validation = ProtectedElementsValid.HasValue || PackageIntegrityValid.HasValue ? new
            {
                scope = "docupatch",
                safety_checks_passed = ProtectedElementsValid == true && PackageIntegrityValid == true,
                protected_elements = ValidationStatus(ProtectedElementsValid),
                package_integrity = ValidationStatus(PackageIntegrityValid),
                message = ValidationMessage
            } : null,
            error = Error != null ? new { code = ErrorCode, message = Error, suggestion = ErrorSuggestion, context = ErrorContext } : null,
            total_commands = Total,
            not_run = NotRun,
            changes = Succeeded.Select(cmd => new
            {
                index = cmd.Index,
                type = GetChangeTypeString(cmd),
                element_type = cmd.ElementType,
                element_id = cmd.CreatedId ?? cmd.ModifiedId ?? cmd.DeletedId,
                created_ids = cmd.CreatedIds.Count > 1 ? cmd.CreatedIds : null,
                before = cmd.Before,
                after = cmd.After,
                before_style = cmd.BeforeStyle,
                after_style = cmd.AfterStyle,
                details = cmd.Details
            }).ToList(),
            errors = Failed.Select(cmd => new
            {
                index = cmd.Index,
                code = cmd.ErrorCode,
                message = cmd.Error,
                suggestion = cmd.Suggestion,
                context = cmd.ErrorContext
            }).ToList(),
            created_ids = CreatedIds.Count > 0 ? CreatedIds : null,
            warnings = Warnings.Count > 0 ? Warnings : null
        };
    }

    /// <summary>
    /// Gets the change type as a lowercase string for JSON output.
    /// </summary>
    private static string GetChangeTypeString(CommandResult cmd)
    {
        if (cmd.ChangeType.HasValue)
        {
            return cmd.ChangeType.Value switch
            {
                ChangeType.Added => "added",
                ChangeType.Modified => "modified",
                ChangeType.Deleted => "deleted",
                ChangeType.Moved => "moved",
                ChangeType.StyleChanged => "style_changed",
                _ => "changed"
            };
        }
        
        // Infer from IDs
        if (cmd.CreatedId != null || cmd.CreatedIds.Count > 0) return "added";
        if (cmd.DeletedId != null) return "deleted";
        if (cmd.BeforeStyle != null && cmd.AfterStyle != null) return "style_changed";
        if (cmd.ModifiedId != null) return "modified";
        return "changed";
    }
}
