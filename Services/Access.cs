using System.Security.Cryptography;
using System.Text;
using ExamMode.Models;

namespace ExamMode.Services;

/// <summary>多级权限：1 监考员（StopPin）· 2 教务（AcademicPin）· 3 管理员（AdminPin）。未单独设置的高级别 PIN 沿用低一级的 PIN，保持与 v1.1 的单 PIN 行为兼容。</summary>
public static class Access
{
    public const int None = 0, Invigilator = 1, Academic = 2, Admin = 3;

    public static string LevelName(int level) => level switch { 1 => "监考员", 2 => "教务", 3 => "管理员", _ => "本机" };

    public static string EffectivePin(ExamSettings s, int level)
    {
        var p1 = s.StopPin;
        var p2 = s.AcademicPin.Length > 0 ? s.AcademicPin : p1;
        var p3 = s.AdminPin.Length > 0 ? s.AdminPin : p2;
        return level switch { 1 => p1, 2 => p2, 3 => p3, _ => "" };
    }

    /// <summary>是否配置了任何一级 PIN。</summary>
    public static bool AnyPin(ExamSettings s) => EffectivePin(s, 1).Length > 0 || EffectivePin(s, 2).Length > 0 || EffectivePin(s, 3).Length > 0;

    /// <summary>输入的 PIN 对应的最高级别；0 表示不匹配任何一级。</summary>
    public static int LevelOf(ExamSettings s, string? pin)
    {
        pin ??= "";
        for (var level = 3; level >= 1; level--)
        {
            var effective = EffectivePin(s, level);
            if (effective.Length > 0 && Same(effective, pin)) return level;
        }
        return 0;
    }

    /// <summary>检查 PIN 是否满足所需级别；返回通过后的操作者名称。</summary>
    public static (bool Ok, string Actor, string Error) Check(ExamSettings s, string? pin, int required)
    {
        if (required <= None || EffectivePin(s, required).Length == 0)
        {
            var known = LevelOf(s, pin);
            return (true, known > 0 ? LevelName(known) : "本机", "");
        }
        var level = LevelOf(s, pin);
        if (level >= required) return (true, LevelName(level), "");
        return (false, "", level == 0 ? "PIN 不正确" : $"权限不足，需要「{LevelName(required)}」及以上的 PIN");
    }

    private static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

/// <summary>需要二次确认码的操作（例如超长延时）。</summary>
public sealed class ConfirmRequiredException(string message) : InvalidOperationException(message);
