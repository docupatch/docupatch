using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Commands;

/// <summary>
/// Interface for command handlers.
/// Each handler specializes in a category of commands (paragraphs, tables, etc.)
/// </summary>
public interface ICommandHandler
{
    /// <summary>
    /// Executes a command and populates the result.
    /// </summary>
    void Execute(Command command, CommandContext context, CommandResult result);
}
