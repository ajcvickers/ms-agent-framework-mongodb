namespace MongoDB.AgentFramework;

/// <summary>
/// The names this package's telemetry is published under, for an application's OpenTelemetry (or other) pipeline:
/// <c>AddSource(MongoDBAgentFrameworkTelemetry.ActivitySourceName)</c> and
/// <c>AddMeter(MongoDBAgentFrameworkTelemetry.MeterName)</c>. Nothing is exported unless the application does so.
/// </summary>
public static class MongoDBAgentFrameworkTelemetry
{
    /// <summary>The name of the <see cref="System.Diagnostics.ActivitySource"/> every operation is traced by.</summary>
    public const string ActivitySourceName = "MongoDB.AgentFramework";

    /// <summary>The name of the <see cref="System.Diagnostics.Metrics.Meter"/> every operation is measured by.</summary>
    public const string MeterName = "MongoDB.AgentFramework";
}
