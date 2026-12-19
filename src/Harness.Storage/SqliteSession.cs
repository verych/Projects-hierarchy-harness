using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

/// <summary>One transaction. Area objects share the connection and transaction.</summary>
internal sealed class SqliteSession : IDataSession
{
    public SqliteSession(SqliteConnection c, SqliteTransaction tx, DateTime now)
    {
        Now = now;
        Teams = new TeamRows(c, tx);
        Tickets = new TicketRows(c, tx);
        Messages = new MessageRows(c, tx);
        History = new HistoryRows(c, tx);
        Runs = new RunRows(c, tx);
        var events = new EventRows(c, tx);
        Events = events;
        AppendedEvents = events.Appended;
        Settings = new SettingsRows(c, tx);
        Tools = new ToolRows(c, tx);
        Workspaces = new WorkspaceRows(c, tx);
        ToolModes = new ToolModeRows(c, tx);
        Schedules = new ScheduleRows(c, tx);
    }

    public ITeamData Teams { get; }
    public ITicketData Tickets { get; }
    public IMessageData Messages { get; }
    public IHistoryData History { get; }
    public IRunData Runs { get; }
    public IEventData Events { get; }
    public ISettingsData Settings { get; }
    public IToolData Tools { get; }
    public IWorkspaceData Workspaces { get; }
    public IToolModeData ToolModes { get; }
    public IScheduleData Schedules { get; }
    public DateTime Now { get; }
    public List<RuntimeEvent> AppendedEvents { get; }
}

/// <summary>Base for area classes: holds the connection and transaction of the session.</summary>
internal abstract class Rows(SqliteConnection c, SqliteTransaction tx)
{
    protected int Exec(string sql, params (string, object?)[] args) => c.Exec(tx, sql, args);
    protected object? Scalar(string sql, params (string, object?)[] args) => c.Scalar(tx, sql, args);
    protected List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args) => c.Query(tx, sql, map, args);
    protected T? One<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args) where T : class =>
        c.Query(tx, sql, map, args).FirstOrDefault();
}
