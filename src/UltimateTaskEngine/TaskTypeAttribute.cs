namespace UltimateTaskEngine;

/// <summary>Gives a task class the stable name that pipelines and callers use to refer to it.</summary>
/// <remarks>The name is independent of the class name, so classes can be renamed safely.</remarks>
/// <param name="name">The type name, for example <c>text.word-count</c>. Case is ignored.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class TaskTypeAttribute(string name) : Attribute
{
    /// <summary>The type name.</summary>
    public string Name { get; } = name;
}
