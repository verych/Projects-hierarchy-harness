using Harness.Core.Model;

namespace Harness.Core.Data;

/// <summary>
/// Storage boundary of Core. Write runs the whole delegate in one short transaction under the
/// single writer lock; nothing external (LLM, HTTP, process, file tool) may be called inside it.
/// Runtime events appended in a write are pushed to the UI only after commit.
/// </summary>
public interface IHarnessStore
{
    T Read<T>(Func<IDataSession, T> work);
    T Write<T>(Func<IDataSession, T> work);

    /// <summary>Raised after commit with the events appended by that transaction.</summary>
    event Action<IReadOnlyList<RuntimeEvent>>? EventsCommitted;

    /// <summary>Set after disk-full or another write failure; new external actions must stop.</summary>
    string? WriteFault { get; }
}

/// <summary>Typed access inside one transaction. Area interfaces keep each contract small.</summary>
public interface IDataSession
{
    ITeamData Teams { get; }
    ITicketData Tickets { get; }
    IMessageData Messages { get; }
    IHistoryData History { get; }
    IRunData Runs { get; }
    IEventData Events { get; }
    ISettingsData Settings { get; }
    IToolData Tools { get; }
    IWorkspaceData Workspaces { get; }
    IToolModeData ToolModes { get; }
    IScheduleData Schedules { get; }
    DateTime Now { get; }
}

public sealed class ConcurrencyException(string message) : Exception(message);

/// <summary>Write refused because storage is unreliable (disk full, newer schema, I/O error).</summary>
public sealed class StorageWriteException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>A database constraint (FK, unique key, trigger) rejected the change.</summary>
public sealed class DataIntegrityException(string message) : Exception(message);
