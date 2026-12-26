namespace UltimateTaskEngine;

/// <summary>Stands in for "no value" as a task's input or output type.</summary>
public readonly record struct None
{
    /// <summary>The only value.</summary>
    public static None Value => default;
}
