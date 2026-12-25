using System.Reflection;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

internal static class OptionsExtensions
{
    private static readonly MethodInfo Clone =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>A changed copy of the options.</summary>
    public static T With<T>(this T options, Action<T> change)
        where T : class
    {
        var copy = (T)Clone.Invoke(options, null)!;
        change(copy);
        return copy;
    }
}
