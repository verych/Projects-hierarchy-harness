using System.Text;
using Harness.Core.Providers;

namespace Harness.Providers;

/// <summary>Renders the logical context as one prompt for CLIs that take a single user turn on stdin.</summary>
public static class Transcript
{
    public static string Render(IReadOnlyList<ProviderMessage> messages)
    {
        if (messages.Count == 0)
            return "[Новых сообщений нет. Продолжи работу по протоколу.]";
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            sb.Append(m.Role == "assistant" ? "### Твой прошлый ответ\n" : "### Входящее\n");
            sb.AppendLine(m.Content).AppendLine();
        }
        sb.Append("Ответь следующим JSON-объектом по протоколу.");
        return sb.ToString();
    }
}
