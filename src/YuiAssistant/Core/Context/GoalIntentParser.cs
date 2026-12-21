using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YuiAssistant.Core.Context;

public enum GoalIntentKind { None, SetGoal, Pause, Resume }

public readonly record struct GoalIntent(GoalIntentKind Kind, string Goal, string Reason)
{
    public static readonly GoalIntent None = new(GoalIntentKind.None, string.Empty, string.Empty);
}

/// <summary>
/// P0.3 п.4: распознавание игровых интентов.
/// Два пути: (1) JSON-команда от Chat-мозга (как у PowerShell-команд), (2) детерминированный
/// разбор короткой голосовой фразы — рефлексы не должны зависеть от LLM.
/// </summary>
public static class GoalIntentParser
{
    private static readonly Regex JsonBlock = new(@"\{[^{}]*\}", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex GoalPhrase = new(
        @"^\s*(юя|юи)?[ ,]*(добудь|добыть|найди|найти|построй|построить|сделай|сделать|иди|идти)\b(?<goal>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>JSON-команда модели: game_goal / game_pause / game_resume.</summary>
    public static GoalIntent ParseModelCommand(string? response)
    {
        if (string.IsNullOrWhiteSpace(response)) return GoalIntent.None;
        foreach (Match m in JsonBlock.Matches(response))
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Value);
                var root = doc.RootElement;
                if (!root.TryGetProperty("action", out var actionEl)) continue;
                var action = (actionEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                switch (action)
                {
                    case "game_goal" or "set_goal":
                        var goal = root.TryGetProperty("goal", out var g) ? g.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(goal))
                            return new GoalIntent(GoalIntentKind.SetGoal, goal!.Trim(), "chat-json");
                        break;
                    case "game_pause" or "pause":
                        return new GoalIntent(GoalIntentKind.Pause, string.Empty, "chat-json");
                    case "game_resume" or "resume" or "game_continue":
                        return new GoalIntent(GoalIntentKind.Resume, string.Empty, "chat-json");
                }
            }
            catch (JsonException) { /* не JSON-команда — обычный текст */ }
        }
        return GoalIntent.None;
    }

    /// <summary>Короткая голосовая фраза пользователя: пауза/продолжение/новая цель.</summary>
    public static GoalIntent ParseUserPhrase(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return GoalIntent.None;
        var text = message.Trim();
        if (text.Length > 160) return GoalIntent.None; // длинные реплики — обычный диалог
        var lower = text.ToLowerInvariant();

        if (Regex.IsMatch(lower, @"^(юя|юи)?[ ,]*(стоп|пауза|остановись|остановить|замри)\b"))
            return new GoalIntent(GoalIntentKind.Pause, string.Empty, "voice-phrase");
        if (Regex.IsMatch(lower, @"^(юя|юи)?[ ,]*(продолжай|продолжить|возобнови|работай дальше)\b"))
            return new GoalIntent(GoalIntentKind.Resume, string.Empty, "voice-phrase");

        var match = GoalPhrase.Match(text);
        if (match.Success)
        {
            var goal = match.Groups["goal"].Value.Trim().Trim('.', '!', '?');
            if (goal.Length > 0)
                return new GoalIntent(GoalIntentKind.SetGoal, text.Trim(), "voice-phrase");
        }
        return GoalIntent.None;
    }
}
