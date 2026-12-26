namespace UltimateTaskEngine.Tests;

public class PipelineDefinitionTests
{
    public static TheoryData<string, PipelineBuilder, string> Mistakes => new()
    {
        { "no steps", New(), "no steps" },
        { "no name", new PipelineBuilder(" ").Step("a", "toy.gate"), "needs a name" },
        { "bad id", New().Step("1 a", "toy.gate"), "'1 a'" },
        { "same id", New().Step("a", "toy.gate").Step("A", "toy.gate"), "More than one step has the id 'A'" },
        { "unknown task", New().Step("a", "toy.missing"), "no task type named 'toy.missing'" },
        { "missing input", New().Step("a", "toy.word-count"), "an input of type System.String is needed" },
        { "unknown source", New().Step("a", "toy.word-count", StepInput.From("ghost")), "no step 'ghost'" },
        { "unknown after", New().Step("a", "toy.gate", null, "ghost"), "no step 'ghost'" },
        { "unknown output", New().Step("a", "toy.gate").Returns("ghost"), "no step 'ghost'" },
        { "wrong value", New().Step("a", "toy.word-count", StepInput.Value(1)), "the value is System.Int32" },
        {
            "wrong source type",
            New().Step("a", "toy.word-count", StepInput.Value("x")).Step("b", "toy.word-count", StepInput.From("a")),
            "step 'a' returns System.Int32"
        },
        {
            "missing field",
            New().Step("a", "toy.calculate", StepInput.Fields(("left", StepInput.Value(1)))),
            "field 'Right' of type System.Int32 is missing"
        },
        {
            "unknown field",
            New().Step("a", "toy.picky", StepInput.Fields(("number", StepInput.Value(1)), ("extra", StepInput.Value(1)))),
            "no field 'extra'"
        },
        {
            "field twice",
            New().Step("a", "toy.picky", StepInput.Fields(("number", StepInput.Value(1)), ("Number", StepInput.Value(1)))),
            "given more than once"
        },
        {
            "wrong field type",
            New().Step("a", "toy.picky", StepInput.Fields(("number", StepInput.Value("x")))),
            "field 'number'"
        },
        {
            "fields for a type without one constructor",
            New().Step("a", "toy.word-count", StepInput.Fields(("length", StepInput.Value(1)))),
            "exactly one public constructor"
        },
        { "condition that isn't true/false", New().Step("a", "toy.gate").When(StepInput.Value("yes")), "condition 'when'" },
        {
            "condition from a step that isn't true/false",
            New().Step("a", "toy.word-count", StepInput.Value("x")).Step("b", "toy.gate").Unless(StepInput.From("a")),
            "condition 'unless': System.Boolean is needed, but step 'a' returns System.Int32"
        },
        { "unknown condition source", New().Step("a", "toy.gate").When(StepInput.From("ghost")), "no step 'ghost'" },
        {
            "cycle through a condition",
            New().Step("a", "toy.is-long", StepInput.Value("x"), "b").Step("b", "toy.gate").When(StepInput.From("a")),
            "circle: 'a', 'b'"
        },
        { "waits for itself", New().Step("a", "toy.gate", null, "a"), "circle: 'a'" },
        {
            "cycle",
            New().Step("free", "toy.gate").Step("a", "toy.gate", null, "c").Step("b", "toy.gate", null, "a").Step("c", "toy.gate", null, "b"),
            "circle: 'a', 'b', 'c'"
        },
    };

    [Theory]
    [MemberData(nameof(Mistakes), DisableDiscoveryEnumeration = true)]
    public async Task Mistakes_are_found_before_anything_runs(string name, PipelineBuilder builder, string expected)
    {
        await using var fixture = new EngineFixture();

        var error = Assert.Throws<PipelineDefinitionException>(() => fixture.Engine.CreatePipeline(builder.Build()));

        Assert.True(error.Errors.Count == 1, $"{name}: {error.Message}");
        Assert.Contains(expected, error.Errors[0]);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task All_mistakes_are_reported_together()
    {
        await using var fixture = new EngineFixture();
        var definition = New().Step("a", "toy.missing").Step("b", "toy.word-count").Returns("ghost").Build();

        var error = Assert.Throws<PipelineDefinitionException>(() => fixture.Engine.CreatePipeline(definition));

        Assert.Equal(3, error.Errors.Count);
    }

    private static PipelineBuilder New() => new("test");
}
