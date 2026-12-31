namespace UltimateTaskEngine.Tasks;

/// <summary>Registers the tasks that work with places.</summary>
public static class GeoTasks
{
    /// <summary>
    /// Registers the tasks that work with coordinates in tables. Their names start with <c>geo.</c>. They only calculate:
    /// nothing is looked up on the internet.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddGeoTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return engine
            .AddTask<GeoDistanceTask>()
            .AddTask<GeoNearestTask>()
            .AddTask<GeoConvertTask>()
            .AddTask<ToGeoJsonTask>()
            .AddTask<FromGeoJsonTask>()
            .AddTask<ToKmlTask>();
    }
}
