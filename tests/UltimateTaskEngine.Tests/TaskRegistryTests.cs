using Microsoft.Extensions.DependencyInjection;

namespace UltimateTaskEngine.Tests;

public class TaskRegistryTests
{
    [Fact]
    public void Assembly_scan_finds_tasks_and_their_types()
    {
        var registry = Build(engine => engine.AddTasksFrom(new AssemblyOf(typeof(WordCountTask), typeof(ThrowTask), typeof(BadTasks.NoName))));

        var descriptor = registry.Get("toy.word-count");

        Assert.Equal(2, registry.Descriptors.Count);
        Assert.Equal(typeof(WordCountTask), descriptor.ImplementationType);
        Assert.Equal(typeof(string), descriptor.InputType);
        Assert.Equal(typeof(int), descriptor.OutputType);
    }

    [Fact]
    public void Names_ignore_case() =>
        Assert.True(Build(engine => engine.AddTask<WordCountTask>()).TryGet("TOY.Word-Count", out _));

    [Fact]
    public void Unknown_name_is_reported_by_name()
    {
        var error = Assert.Throws<KeyNotFoundException>(() => Build(_ => { }).Get("toy.missing"));

        Assert.Contains("toy.missing", error.Message);
    }

    [Fact]
    public void Same_class_twice_is_harmless() =>
        Assert.Single(Build(engine => engine.AddTask<WordCountTask>().AddTask<WordCountTask>()).Descriptors);

    [Fact]
    public void Two_classes_with_one_name_are_rejected()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => Build(engine => engine.AddTask<WordCountTask>().AddTask<BadTasks.SameName>()));

        Assert.Contains(nameof(WordCountTask), error.Message);
        Assert.Contains(nameof(BadTasks.SameName), error.Message);
    }

    [Fact]
    public void Class_without_a_name_is_rejected() =>
        Assert.Throws<ArgumentException>(() => Build(engine => engine.AddTask<BadTasks.NoName>()));

    [Fact]
    public void Class_that_is_not_a_task_is_rejected() =>
        Assert.Throws<ArgumentException>(() => Build(engine => engine.AddTask<BadTasks.NotATask>()));

    [Fact]
    public void Class_with_two_contracts_is_rejected() =>
        Assert.Throws<ArgumentException>(() => Build(engine => engine.AddTask<BadTasks.TwoContracts>()));

    [Fact]
    public void Separate_registration_calls_add_up()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddUltimateTaskEngine(engine => engine.AddTask<WordCountTask>());
        services.AddUltimateTaskEngine(engine => engine.AddTask<ThrowTask>());
        using var provider = services.BuildServiceProvider();

        Assert.Equal(2, provider.GetRequiredService<TaskEngine>().Registry.Descriptors.Count);
    }

    private static TaskRegistry Build(Action<TaskEngineBuilder> configure)
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(configure)
            .BuildServiceProvider();
        return provider.GetRequiredService<TaskRegistry>();
    }
}
