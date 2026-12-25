namespace Antiphon.Server.Application.Interfaces;

/// <summary>Notifies the card-file ownership lookup after server Git may have restored files.</summary>
public interface ICardFileBoardLookup
{
    void NoteServerGit(string repository, IReadOnlyList<string> arguments);
    void NoteServerGit(string repository, string arguments);
}
