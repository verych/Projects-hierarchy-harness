using System.Text;

namespace Harness.Core.Tools;

/// <summary>The tool section of the system prompt: exactly the admitted tools and how this transport calls them.</summary>
public static class ToolPrompt
{
    public const string None = "Инструментов для файлов, Git и команд в этом ходе у тебя нет.";

    public static string For(AdmittedTools admitted)
    {
        var tools = admitted.Tools.Select(ToolCatalog.Find).OfType<ToolDefinition>().DistinctBy(t => t.Name).ToList();
        if (tools.Count == 0)
            return None;
        var sb = new StringBuilder();
        sb.AppendLine(admitted.Transport == ToolAdmission.Json
            ? "Инструменты (вызываются как команды в commands: operation = имя инструмента, payload = аргументы):"
            : "Инструменты харнеса вызываются напрямую как инструменты (функции), а не через commands:");
        foreach (var tool in tools)
            sb.AppendLine($"- {tool.Name}: {tool.Description} Аргументы: {Arguments(tool)}.");
        sb.AppendLine("Права проверяет ядро перед каждым вызовом. Для изменения существующего файла передавай expectedVersion из fs_stat или fs_read.");
        sb.Append("Результат ApprovalRequired означает, что операция ждёт решения пользователя: не повторяй её и заверши ход ответом " +
                  "{\"commands\":[]}. Ядро само выполнит сохранённый вызов после разрешения и пришлёт результат.");
        return sb.ToString();
    }

    private static string Arguments(ToolDefinition tool)
    {
        var required = tool.Schema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
        return string.Join(", ", tool.Schema.GetProperty("properties").EnumerateObject()
            .Select(p => required.Contains(p.Name) ? p.Name : p.Name + "?"));
    }
}
