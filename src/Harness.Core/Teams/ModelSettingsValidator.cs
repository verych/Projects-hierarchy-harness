using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Teams;

/// <summary>
/// Unsupported values are rejected with an explanation instead of being sent silently (spec 02, 09 #4).
/// Unknown support is not permission: without capabilities only Default values are accepted.
/// </summary>
public static class ModelSettingsValidator
{
    public static IReadOnlyList<string> Validate(string modelId, ModelSettings settings, ProviderCapabilities? caps)
    {
        var errors = new List<string>();
        if (caps is null)
        {
            if (HasOverrides(settings))
                errors.Add("Возможности провайдера не проверены: доступны только значения Default. Нажмите \"Проверить подключение\".");
            return errors;
        }

        var model = caps.FindModel(modelId);
        if (model is null)
        {
            if (!caps.AllowsCustomModel || string.IsNullOrWhiteSpace(modelId))
                errors.Add($"Модель \"{modelId}\" не поддерживается этим адаптером.");
            else if (HasOverrides(settings))
                errors.Add("Для модели вне проверенного списка доступны только значения Default.");
            return errors;
        }

        if (settings.ReasoningEffort is { } effort && !model.ReasoningEfforts.Contains(effort, StringComparer.OrdinalIgnoreCase))
            errors.Add($"Reasoning effort \"{effort}\" не поддерживается моделью {model.Id}.");
        if (settings.Thinking is { } thinking && !model.ThinkingModes.Contains(thinking, StringComparer.OrdinalIgnoreCase))
            errors.Add($"Режим thinking \"{thinking}\" не поддерживается моделью {model.Id}.");
        if (settings.Temperature is not null && !model.SupportsTemperature)
            errors.Add($"Temperature не поддерживается моделью {model.Id} в этом адаптере.");
        if (settings.Temperature is < 0 or > 2)
            errors.Add("Temperature должна быть в диапазоне 0..2.");
        if (settings.MaxOutputTokens is not null && !model.SupportsMaxOutputTokens)
            errors.Add($"Max output не поддерживается моделью {model.Id} в этом адаптере.");
        if (settings.MaxOutputTokens is <= 0)
            errors.Add("Max output должен быть положительным.");
        return errors;
    }

    public static IReadOnlyList<string> ValidateRun(RunSettings run)
    {
        var errors = new List<string>();
        if (run.MaxTurns is < 1 or > 200) errors.Add("Max turns должен быть от 1 до 200.");
        if (run.StepTimeoutSeconds is < 5 or > 7200) errors.Add("Таймаут шага должен быть от 5 до 7200 секунд.");
        if (run.MaxRetries is < 0 or > 20) errors.Add("Число повторов должно быть от 0 до 20.");
        return errors;
    }

    private static bool HasOverrides(ModelSettings s) =>
        s.ReasoningEffort is not null || s.Thinking is not null || s.Temperature is not null || s.MaxOutputTokens is not null;
}
