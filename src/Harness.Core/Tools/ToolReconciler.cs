using System.Runtime.Versioning;
using System.Text.Json;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Tools.Files;

namespace Harness.Core.Tools;

/// <summary>What reconciliation found for one OutcomeUnknown call.</summary>
public sealed record ReconcileResult(Guid InvocationId, ToolInvocationState State, string Explanation);

/// <summary>
/// Reconciliation of OutcomeUnknown (plan 19.5, 20.5): the durable plan written before the side effect is
/// compared with what is on disk now. Applied means Completed, untouched means Failed (nothing happened),
/// anything else stays OutcomeUnknown with an explanation for the user. Nothing is ever retried here.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ToolReconciler(IHarnessStore store, RuntimeLog log, Func<string, string, string?>? gitHead = null)
{
    public ReconcileResult Reconcile(Guid invocationId)
    {
        var invocation = store.Read(s => s.Tools.GetInvocation(invocationId)) ?? throw HarnessException.NotFound("Вызов инструмента");
        if (invocation.State != ToolInvocationState.OutcomeUnknown)
            throw HarnessException.Invalid("Сверка нужна только для вызовов с неизвестным исходом.");
        var (state, why) = Evaluate(invocation);
        store.Write(s =>
        {
            var current = s.Tools.GetInvocation(invocationId)!;
            if (current.State != ToolInvocationState.OutcomeUnknown)
                return 0;
            current.State = state;
            current.ErrorCode = state == ToolInvocationState.OutcomeUnknown ? "OutcomeUnknown" : state == ToolInvocationState.Failed ? "NotApplied" : null;
            current.ResultSummary = log.Masker.Apply(why);
            current.FinishedAt ??= s.Now;
            s.Tools.UpdateInvocation(current);
            var run = s.Runs.Get(current.RunId)!;
            log.Emit(s, EventScope.Of(run), EventTypes.ToolFinished, $"Сверка {current.Tool}: {why}",
                state == ToolInvocationState.OutcomeUnknown ? EventSeverity.Warning : EventSeverity.Info, byUser: true,
                details: new { current.Id, state = state.ToString() });
            return 0;
        });
        return new ReconcileResult(invocationId, state, why);
    }

    private (ToolInvocationState, string) Evaluate(ToolInvocation invocation)
    {
        if (invocation.EffectJson is not { } json)
            return (ToolInvocationState.OutcomeUnknown, "План действия не был записан до сбоя: проверьте результат вручную.");
        var effect = JsonDocument.Parse(json).RootElement;
        string Str(string name) => effect.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        switch (Str("kind"))
        {
            case "write" or "patch" or "delete":
            {
                var now = FileBackupStore.CurrentVersion(Str("path"));
                var after = Str("kind") == "delete" ? FileVersion.Absent : Str("after");
                return now == after ? (ToolInvocationState.Completed, "Изменение применено: файл в состоянии после операции.")
                    : now == Str("before") ? (ToolInvocationState.Failed, "Изменение не применено: файл в исходном состоянии.")
                    : (ToolInvocationState.OutcomeUnknown, "Файл не совпадает ни с исходной, ни с новой версией: его изменили ещё раз. Нужна ручная проверка.");
            }
            case "move":
            {
                var source = FileBackupStore.CurrentVersion(Str("source"));
                var destination = FileBackupStore.CurrentVersion(Str("destination"));
                return source == FileVersion.Absent && destination == Str("before") ? (ToolInvocationState.Completed, "Перенос выполнен.")
                    : source == Str("before") && destination == FileVersion.Absent ? (ToolInvocationState.Failed, "Перенос не выполнен.")
                    : (ToolInvocationState.OutcomeUnknown, "Исходный файл и назначение в неожиданном состоянии: нужна ручная проверка.");
            }
            case "mkdir":
                return Directory.Exists(Str("path")) ? (ToolInvocationState.Completed, "Каталог существует.")
                    : (ToolInvocationState.Failed, "Каталог не создан.");
            case "rmdir":
                return Directory.Exists(Str("path")) ? (ToolInvocationState.Failed, "Каталог на месте: удаление не выполнено.")
                    : (ToolInvocationState.Completed, "Каталог удалён.");
            case "git-commit" when gitHead is not null:
            {
                var head = gitHead(Str("repo"), Str("ref"));
                return head == Str("after") ? (ToolInvocationState.Completed, "Коммит создан и ветка указывает на него.")
                    : head == Str("before") ? (ToolInvocationState.Failed, "Ветка не сдвинулась: коммит не применён.")
                    : (ToolInvocationState.OutcomeUnknown, "Ветка указывает на другой коммит: нужна ручная проверка.");
            }
            default:
                return (ToolInvocationState.OutcomeUnknown, "Для этого действия автоматическая сверка невозможна: проверьте вручную.");
        }
    }
}
