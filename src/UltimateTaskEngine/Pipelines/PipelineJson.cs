using System.Text.Json;
using System.Text.Json.Serialization;

namespace UltimateTaskEngine;

/// <summary>Reads a <see cref="PipelineDefinition"/> from JSON.</summary>
/// <remarks>
/// A step's <c>input</c> holds exactly one of <c>from</c> (a step id, or <c>$input</c> for the pipeline's
/// input, optionally with members such as <c>orders.Rows</c>; see <see cref="StepInput.From"/>), <c>value</c> (any JSON value), <c>fields</c> (names, each
/// with an input of its own) or <c>list</c> (items, each with an input of its own).
/// A step's <c>when</c> and <c>unless</c> conditions, and its <c>forEach</c> list, are written the same way;
/// <c>parallel</c> is a number. In a step with <c>forEach</c>, <c>$item</c> is the item, and <c>$matching.pdf</c>
/// what step <c>pdf</c>, with a <c>forEach</c> over the same list, made for that item.
/// Unknown and repeated properties are errors. Comments and trailing commas are allowed.
/// </remarks>
public static class PipelineJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads a definition. Like one written in C#, it isn't checked against task types yet.</summary>
    /// <param name="json">The JSON text.</param>
    /// <returns>The definition.</returns>
    /// <exception cref="PipelineDefinitionException">The text isn't valid JSON or doesn't describe a pipeline.</exception>
    public static PipelineDefinition Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        PipelineModel model;
        try
        {
            model = JsonSerializer.Deserialize<PipelineModel>(json, Options)
                ?? throw new JsonException("The JSON is null.");
        }
        catch (JsonException exception)
        {
            throw new PipelineDefinitionException(null, [exception.Message], exception);
        }

        var errors = new List<string>();
        var steps = new List<PipelineStep>();
        foreach (var step in model.Steps)
        {
            if (step is null)
            {
                errors.Add("A step is null.");
                continue;
            }

            var input = step.Input is null ? null : ReadInput(step.Input, $"step '{step.Id}'", errors);
            var when = step.When is null ? null : ReadInput(step.When, $"step '{step.Id}', condition 'when'", errors);
            var unless = step.Unless is null ? null : ReadInput(step.Unless, $"step '{step.Id}', condition 'unless'", errors);
            var forEach = step.ForEach is null ? null : ReadInput(step.ForEach, $"step '{step.Id}', 'forEach'", errors);
            steps.Add(new PipelineStep(step.Id, step.Task, input, step.After ?? [], when, unless, forEach, step.Parallel));
        }

        return errors.Count == 0
            ? new PipelineDefinition(model.Name, steps, model.Output)
            : throw new PipelineDefinitionException(model.Name, errors);
    }

    private static StepInput? ReadInput(InputModel? input, string path, List<string> errors)
    {
        var hasValue = input?.Value.ValueKind is not (null or JsonValueKind.Undefined);
        switch (input)
        {
            case { From: { } from, Fields: null, List: null } when !hasValue:
                return StepInput.From(from);

            case { From: null, Fields: null, List: null } when hasValue:
                return StepInput.Value(input.Value);

            case { From: null, Fields: { } fields, List: null } when !hasValue:
                var sources = new List<(string, StepInput)>();
                foreach (var (name, field) in fields)
                {
                    if (ReadInput(field, $"{path}, field '{name}'", errors) is { } source)
                    {
                        sources.Add((name, source));
                    }
                }

                return StepInput.Fields([.. sources]);

            case { From: null, Fields: null, List: { } list } when !hasValue:
                return StepInput.List([.. list.Select((item, i) => ReadInput(item, $"{path}, item {i + 1}", errors)).OfType<StepInput>()]);

            default:
                errors.Add($"In {path}: the input needs exactly one of 'from', 'value', 'fields' or 'list'.");
                return null;
        }
    }

    private sealed record PipelineModel(string Name, IReadOnlyList<StepModel?> Steps, string? Output = null);

    private sealed record StepModel(
        string Id,
        string Task,
        InputModel? Input = null,
        IReadOnlyList<string>? After = null,
        InputModel? When = null,
        InputModel? Unless = null,
        InputModel? ForEach = null,
        int? Parallel = null);

    private sealed record InputModel(
        string? From = null,
        JsonElement Value = default,
        IReadOnlyDictionary<string, InputModel?>? Fields = null,
        IReadOnlyList<InputModel?>? List = null);
}
