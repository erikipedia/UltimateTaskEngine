using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace UltimateTaskEngine;

/// <summary>Checks one definition and turns it into a <see cref="Pipeline"/>.</summary>
internal sealed partial class PipelineCompiler(PipelineDefinition definition, TaskRegistry registry)
{
    private static readonly JsonSerializerOptions JsonValueOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly List<string> _errors = [];
    private readonly List<InputUse> _inputUses = [];
    private readonly Dictionary<string, int> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskDescriptor?[] _tasks = new TaskDescriptor?[definition.Steps.Count];

    // What each step returns: the task's output, or for a step with forEach, a list of them.
    private readonly Type?[] _outputTypes = new Type?[definition.Steps.Count];

    // While binding the input of a step with forEach, the items' type; otherwise $item can't be used.
    private Type? _itemType;

    // While binding the input of a step with forEach, that step; otherwise $matching can't be used.
    private int? _loop;

    public Pipeline Compile()
    {
        var steps = definition.Steps;
        if (string.IsNullOrWhiteSpace(definition.Name))
        {
            _errors.Add("The pipeline needs a name.");
        }

        if (steps.Count == 0)
        {
            _errors.Add("The pipeline has no steps.");
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var (id, taskType) = (steps[i].Id, steps[i].TaskType);
            // It can come from JSON, so it can be null.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (id is null || !StepIdPattern().IsMatch(id))
            {
                _errors.Add($"Step id '{id}' must start with a letter and contain only letters, digits, '-' and '_'.");
            }
            else if (!_indexes.TryAdd(id, i))
            {
                _errors.Add($"More than one step has the id '{id}'.");
            }

            // It can come from JSON, so it can be null.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (taskType is null || !registry.TryGet(taskType, out _tasks[i]))
            {
                _errors.Add($"Step '{id}': no task type named '{taskType}' is registered.");
            }
            else
            {
                _outputTypes[i] = steps[i].ForEach is null ? _tasks[i]!.OutputType : typeof(IReadOnlyList<>).MakeGenericType(_tasks[i]!.OutputType);
            }

            if (steps[i].Parallel is { } parallel && (steps[i].ForEach is null || parallel < 1))
            {
                _errors.Add(steps[i].ForEach is null
                    ? $"Step '{id}': 'parallel' only applies to a step with 'forEach'."
                    : $"Step '{id}': 'parallel' must be at least 1, but is {parallel}.");
            }
        }

        var inputs = new Func<PipelineValues, object?>?[steps.Count];
        var items = new Func<PipelineValues, IReadOnlyList<object?>>?[steps.Count];
        var conditions = new List<PipelineCondition>[steps.Count];
        var dependencies = new HashSet<int>[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            dependencies[i] = [];
            foreach (var other in steps[i].After ?? [])
            {
                FindStep(other, $"step '{steps[i].Id}'", dependencies[i]);
            }

            if (steps[i].ForEach is { } forEach)
            {
                (items[i], _itemType) = BindItems(forEach, $"step '{steps[i].Id}', 'forEach'", dependencies[i]);
                _loop = i;
            }

            if (_tasks[i] is { } task)
            {
                inputs[i] = BindStep(steps[i], task, dependencies[i]);
            }

            (_itemType, _loop) = (null, null);

            conditions[i] = [];
            BindCondition("when", steps[i].When, required: true, steps[i].Id, conditions[i], dependencies[i]);
            BindCondition("unless", steps[i].Unless, required: false, steps[i].Id, conditions[i], dependencies[i]);
        }

        int? output = definition.Output is null ? null : FindStep(definition.Output, "the pipeline's output", []);
        var dependents = new List<int>[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            dependents[i] = [];
        }

        for (var i = 0; i < steps.Count; i++)
        {
            foreach (var dependency in dependencies[i])
            {
                dependents[dependency].Add(i);
            }
        }

        if (_errors.Count == 0)
        {
            CheckForCycles(dependencies, dependents);
        }

        if (_errors.Count > 0)
        {
            throw new PipelineDefinitionException(definition.Name, _errors);
        }

        var nodes = steps.Select((step, i) => new PipelineNode(
            step.Id,
            _tasks[i]!,
            inputs[i]!,
            conditions[i],
            dependencies[i].Count,
            dependents[i],
            items[i],
            step.Parallel ?? 1));
        return new Pipeline(definition, registry, [.. nodes], output, _inputUses);
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]*\z")]
    private static partial Regex StepIdPattern();

    /// <summary>Reads a JSON value as the type that's needed, as fixed JSON values are. Returns any other value unchanged.</summary>
    /// <exception cref="ArgumentException">The JSON doesn't fit the type.</exception>
    internal static object? FromJson(object? value, Type target)
    {
        if (value is not JsonElement json || target.IsAssignableFrom(typeof(JsonElement)))
        {
            return value;
        }

        try
        {
            return json.Deserialize(target, JsonValueOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new ArgumentException($"The JSON value can't be read as {target}. {exception.Message}", exception);
        }
    }

    /// <summary>Reads text, such as a setting, as a type: <c>5</c> as a number, <c>2026-01-31</c> as a date.</summary>
    /// <exception cref="ArgumentException">It can't be read as that type.</exception>
    internal static object? FromText(string text, Type target)
    {
        // Settings files write true as True.
        var json = bool.TryParse(text, out var flag) ? (flag ? "true" : "false") : text;
        try
        {
            return JsonSerializer.Deserialize(json, target, JsonValueOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Not a number, true or false, a list or an object. Dates and names of choices are text in JSON.
        }

        try
        {
            return JsonSerializer.SerializeToElement(text).Deserialize(target, JsonValueOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new ArgumentException($"'{text}' can't be read as {target}.", exception);
        }
    }

    private static object? DefaultOf(ParameterInfo parameter) =>
        parameter.DefaultValue is null && parameter.ParameterType.IsValueType
            ? Activator.CreateInstance(parameter.ParameterType)
            : parameter.DefaultValue;

    private Func<PipelineValues, object?>? BindStep(PipelineStep step, TaskDescriptor task, HashSet<int> dependencies)
    {
        var path = $"step '{step.Id}'";
        if (step.Input is not null)
        {
            return Bind(step.Input, task.InputType, path, dependencies);
        }

        if (task.InputType == typeof(None))
        {
            return _ => None.Value;
        }

        _errors.Add($"In {path}: an input of type {task.InputType} is needed.");
        return null;
    }

    private void BindCondition(
        string name, StepInput? input, bool required, string stepId, List<PipelineCondition> conditions, HashSet<int> dependencies)
    {
        if (input is not null && Bind(input, typeof(bool), $"step '{stepId}', condition '{name}'", dependencies) is { } getValue)
        {
            conditions.Add(new PipelineCondition(name, getValue, required));
        }
    }

    private Func<PipelineValues, object?>? Bind(StepInput input, Type target, string path, HashSet<int> dependencies)
    {
        switch (input)
        {
            case StepInput.PipelineInput(null):
                _inputUses.Add(new InputUse(path, target, null));
                return values => FromJson(values.Input, target);

            case StepInput.PipelineInput(var members):
                // Checked when the pipeline is run, against the input it's given.
                _inputUses.Add(new InputUse(path, target, members));
                return values => FromJson(MemberPath.ValueOf(values.Input, members, StepInput.PipelineInputName), target);

            case StepInput.StepOutput(var stepId, null):
                if (FindStep(stepId, path, dependencies) is not { } source)
                {
                    return null;
                }

                if (_outputTypes[source] is { } outputType && !target.IsAssignableFrom(outputType))
                {
                    _errors.Add($"In {path}: {target} is needed, but step '{stepId}' returns {outputType}.");
                }

                return values => values.Outputs[source];

            case StepInput.StepOutput(var stepId, var members):
                return BindMember(stepId, members, target, path, dependencies);

            case StepInput.ItemInput(var members):
                return BindItem(members, target, path);

            case StepInput.MatchingOutput(var stepId, var members):
                return BindMatching(stepId, members, target, path, dependencies);

            case StepInput.FixedValue(JsonElement json) when !target.IsAssignableFrom(typeof(JsonElement)):
                return BindJson(json, target, path);

            case StepInput.FixedValue(var value):
                if (!TaskDescriptor.Accepts(target, value))
                {
                    _errors.Add($"In {path}: {target} is needed, but the value is {value?.GetType().ToString() ?? "null"}.");
                }

                return _ => value;

            case StepInput.FieldSet(var sources):
                return BindFields(sources, target, path, dependencies);

            case StepInput.ItemList(var sources):
                return BindList(sources, target, path, dependencies);

            default:
                throw new InvalidOperationException($"Unknown input kind {input.GetType()}.");
        }
    }

    private Func<PipelineValues, object?>? BindMember(
        string stepId, IReadOnlyList<string> members, Type target, string path, HashSet<int> dependencies)
    {
        if (FindStep(stepId, path, dependencies) is not { } source || _outputTypes[source] is not { } outputType)
        {
            return null;
        }

        if (MemberType(outputType, members, stepId, target, path) is not { } shown)
        {
            return null;
        }

        return values =>
        {
            var value = FromJson(MemberPath.ValueOf(values.Outputs[source], members, stepId), target);
            return TaskDescriptor.Accepts(target, value)
                ? value
                : throw new ArgumentException($"In {path}: {target} is needed, but '{shown}' is {value?.GetType().ToString() ?? "null"}.");
        };
    }

    /// <summary>Checks a member's type against the target. Returns how to show the member, or null if it doesn't fit.</summary>
    private string? MemberType(Type type, IReadOnlyList<string> members, string name, Type target, string path)
    {
        var memberType = MemberPath.TypeOf(type, members, name, out var error);
        if (memberType is null)
        {
            _errors.Add($"In {path}: {error}");
            return null;
        }

        var shown = MemberPath.Show(name, members);
        if (memberType != typeof(object)
            && !target.IsAssignableFrom(memberType)
            && !target.IsAssignableFrom(Nullable.GetUnderlyingType(memberType)))
        {
            _errors.Add($"In {path}: {target} is needed, but '{shown}' is {memberType}.");
            return null;
        }

        return shown;
    }

    /// <summary>Binds <c>$item</c>, or a member of it, in the input of a step with forEach.</summary>
    private Func<PipelineValues, object?>? BindItem(IReadOnlyList<string>? members, Type target, string path)
    {
        if (_itemType is not { } itemType)
        {
            _errors.Add($"In {path}: '{StepInput.ItemName}' can only be used in the input of a step with 'forEach'.");
            return null;
        }

        return BindPerItem(values => values.Item, itemType, StepInput.ItemName, "the items are", members, target, path);
    }

    /// <summary>Binds <c>$matching.step</c>, or a member of it, in the input of a step with forEach.</summary>
    private Func<PipelineValues, object?>? BindMatching(
        string? stepId, IReadOnlyList<string>? members, Type target, string path, HashSet<int> dependencies)
    {
        if (string.IsNullOrEmpty(stepId))
        {
            _errors.Add($"In {path}: '{StepInput.MatchingName}' needs a step's id after it, such as '{StepInput.MatchingName}.report'.");
            return null;
        }

        var name = $"{StepInput.MatchingName}.{stepId}";
        if (_loop is not { } loop)
        {
            _errors.Add($"In {path}: '{name}' can only be used in the input of a step with 'forEach'.");
            return null;
        }

        if (FindStep(stepId, path, dependencies) is not { } source)
        {
            return null;
        }

        if (definition.Steps[source].ForEach is null)
        {
            _errors.Add($"In {path}: '{name}' needs step '{stepId}' to have a 'forEach' too. For its whole output, use '{stepId}'.");
            return null;
        }

        if (!IsSameList(ListOf(loop), ListOf(source)))
        {
            _errors.Add($"In {path}: '{name}' needs step '{stepId}' to go through the same list, but its 'forEach' is a different one.");
            return null;
        }

        if (_tasks[source] is not { } task)
        {
            return null;
        }

        return BindPerItem(
            values =>
            {
                var outputs = (Array)values.Outputs[source]!;
                return outputs.Length == values.ItemCount
                    ? outputs.GetValue(values.ItemIndex)
                    : throw new ArgumentException(
                        $"In {path}: '{name}' doesn't fit, because step '{stepId}' had {outputs.Length} items and this one has {values.ItemCount}.");
            },
            task.OutputType,
            name,
            $"'{name}' is",
            members,
            target,
            path);
    }

    /// <summary>
    /// The list that a step with forEach goes through. The outputs of another such step match that step's own list
    /// item by item, so they count as the same one.
    /// </summary>
    private StepInput ListOf(int step)
    {
        var list = definition.Steps[step].ForEach!;

        // Limited, because steps that wait for each other in a circle are only reported later.
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            if (list is not StepInput.StepOutput(var stepId, null)
                || !_indexes.TryGetValue(stepId, out var source)
                || definition.Steps[source].ForEach is not { } inner)
            {
                break;
            }

            list = inner;
        }

        return list;
    }

    private static bool IsSameList(StepInput left, StepInput right) => (left, right) switch
    {
        (StepInput.PipelineInput(var a), StepInput.PipelineInput(var b)) => SameMembers(a, b),
        (StepInput.StepOutput(var a, var membersOfA), StepInput.StepOutput(var b, var membersOfB)) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase) && SameMembers(membersOfA, membersOfB),
        (StepInput.FixedValue(JsonElement a), StepInput.FixedValue(JsonElement b)) => JsonElement.DeepEquals(a, b),
        (StepInput.FixedValue(var a), StepInput.FixedValue(var b)) => ReferenceEquals(a, b),
        _ => false,
    };

    private static bool SameMembers(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        (left ?? []).SequenceEqual(right ?? [], StringComparer.OrdinalIgnoreCase);

    /// <summary>Binds a value that each item has its own of, or a member of it.</summary>
    private Func<PipelineValues, object?>? BindPerItem(
        Func<PipelineValues, object?> get,
        Type type,
        string name,
        string whatItIs,
        IReadOnlyList<string>? members,
        Type target,
        string path)
    {
        var shown = members is null ? name : MemberPath.Show(name, members);
        if (members is null)
        {
            if (type != typeof(object) && !target.IsAssignableFrom(type) && !target.IsAssignableFrom(Nullable.GetUnderlyingType(type)))
            {
                _errors.Add($"In {path}: {target} is needed, but {whatItIs} {type}.");
                return null;
            }
        }
        else if (MemberType(type, members, name, target, path) is null)
        {
            return null;
        }

        return values =>
        {
            var value = FromJson(members is null ? get(values) : MemberPath.ValueOf(get(values), members, name), target);
            return TaskDescriptor.Accepts(target, value)
                ? value
                : throw new ArgumentException($"In {path}: {target} is needed, but '{shown}' is {value?.GetType().ToString() ?? "null"}.");
        };
    }

    /// <summary>Binds a step's forEach list. Returns how to get its items, and their type.</summary>
    private (Func<PipelineValues, IReadOnlyList<object?>>? Items, Type? ItemType) BindItems(StepInput source, string path, HashSet<int> dependencies)
    {
        // The list's type, as far as it's known before running.
        Type? listType = source switch
        {
            StepInput.PipelineInput => typeof(object),
            StepInput.StepOutput(var stepId, null) => _indexes.TryGetValue(stepId, out var i) ? _outputTypes[i] : null,
            StepInput.StepOutput(var stepId, { } members) => _indexes.TryGetValue(stepId, out var i) && _outputTypes[i] is { } type
                ? MemberPath.TypeOf(type, members, stepId, out _)
                : null,
            StepInput.FixedValue(JsonElement) => typeof(JsonElement),
            StepInput.FixedValue(var value) => value?.GetType() ?? typeof(object),
            _ => null,
        };

        if (source is StepInput.FieldSet or StepInput.ItemList or StepInput.ItemInput or StepInput.MatchingOutput)
        {
            var not = source switch
            {
                StepInput.ItemInput => $", and not from '{StepInput.ItemName}'",
                StepInput.MatchingOutput => $", and not from '{StepInput.MatchingName}'",
                _ => "",
            };
            _errors.Add($"In {path}: the list must come from 'from' or 'value'{not}.");
            return (null, null);
        }

        var getList = Bind(source, typeof(object), path, dependencies);
        if (listType is null || getList is null)
        {
            // An unknown step or member has already been reported.
            return (null, typeof(object));
        }

        var itemType = ItemTypeOf(listType);
        if (itemType is null)
        {
            _errors.Add($"In {path}: a list is needed, but it's {listType}.");
            return (null, null);
        }

        return (values => ItemsOf(getList(values), path), itemType);
    }

    /// <summary>The type of a list's items: T for IEnumerable&lt;T&gt;, object if only known when running, null if it isn't a list.</summary>
    private static Type? ItemTypeOf(Type type)
    {
        if (type == typeof(object) || type == typeof(JsonElement))
        {
            return typeof(object);
        }

        if (type == typeof(string))
        {
            return null;
        }

        var enumerable = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? type
            : type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        if (enumerable is not null)
        {
            return enumerable.GetGenericArguments()[0];
        }

        return typeof(System.Collections.IEnumerable).IsAssignableFrom(type) ? typeof(object) : null;
    }

    private static IReadOnlyList<object?> ItemsOf(object? list, string path) => list switch
    {
        null => throw new ArgumentException($"In {path}: the list is null."),
        string => throw new ArgumentException($"In {path}: a list is needed, but it's text."),
        JsonElement { ValueKind: JsonValueKind.Array } json => [.. json.EnumerateArray().Select(e => (object?)e.Clone())],
        JsonElement json => throw new ArgumentException($"In {path}: a list is needed, but it's a JSON {json.ValueKind}."),
        System.Collections.IEnumerable enumerable => [.. enumerable.Cast<object?>()],
        _ => throw new ArgumentException($"In {path}: a list is needed, but it's {list.GetType()}."),
    };

    private Func<PipelineValues, object?>? BindJson(JsonElement json, Type target, string path)
    {
        try
        {
            json.Deserialize(target, JsonValueOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            _errors.Add($"In {path}: the value can't be read as {target}. {exception.Message}");
            return null;
        }

        // Read again for each run, so a task that changes its input can't affect other runs.
        return _ => json.Deserialize(target, JsonValueOptions);
    }

    private Func<PipelineValues, object?>? BindFields(
        IReadOnlyList<KeyValuePair<string, StepInput>> sources, Type target, string path, HashSet<int> dependencies)
    {
        if (DictionaryValueType(target) is { } valueType)
        {
            return BindDictionary(sources, valueType, path, dependencies);
        }

        var constructors = target.IsAbstract ? [] : target.GetConstructors();
        if (constructors.Length != 1)
        {
            _errors.Add($"In {path}: {target} can't be filled in by field, because it needs exactly one public constructor.");
            return null;
        }

        var remaining = new Dictionary<string, StepInput>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, source) in sources)
        {
            if (!remaining.TryAdd(name, source))
            {
                _errors.Add($"In {path}: field '{name}' is given more than once.");
            }
        }

        var arguments = new List<Func<PipelineValues, object?>?>();
        foreach (var parameter in constructors[0].GetParameters())
        {
            if (remaining.Remove(parameter.Name!, out var source))
            {
                arguments.Add(Bind(source, parameter.ParameterType, $"{path}, field '{parameter.Name}'", dependencies));
            }
            else if (parameter.HasDefaultValue)
            {
                var value = DefaultOf(parameter);
                arguments.Add(_ => value);
            }
            else
            {
                _errors.Add($"In {path}: field '{parameter.Name}' of type {parameter.ParameterType} is missing.");
            }
        }

        _errors.AddRange(remaining.Keys.Select(name => $"In {path}: {target} has no field '{name}'."));
        return values => constructors[0].Invoke(
            BindingFlags.DoNotWrapExceptions, binder: null, [.. arguments.Select(a => a!(values))], culture: null);
    }

    /// <summary>The value type, if a new Dictionary&lt;string, T&gt; fits the target.</summary>
    private static Type? DictionaryValueType(Type target)
    {
        if (!target.IsGenericType || target.GetGenericArguments() is not [var key, var value] || key != typeof(string))
        {
            return null;
        }

        return target.IsAssignableFrom(typeof(Dictionary<,>).MakeGenericType(key, value)) ? value : null;
    }

    private Func<PipelineValues, object?> BindDictionary(
        IReadOnlyList<KeyValuePair<string, StepInput>> sources, Type valueType, string path, HashSet<int> dependencies)
    {
        var entries = new List<(string Name, Func<PipelineValues, object?>? Get)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, source) in sources)
        {
            if (!names.Add(name))
            {
                _errors.Add($"In {path}: field '{name}' is given more than once.");
            }

            entries.Add((name, Bind(source, valueType, $"{path}, field '{name}'", dependencies)));
        }

        var dictionaryType = typeof(Dictionary<,>).MakeGenericType(typeof(string), valueType);
        return values =>
        {
            var dictionary = (System.Collections.IDictionary)Activator.CreateInstance(dictionaryType, StringComparer.OrdinalIgnoreCase)!;
            foreach (var (name, get) in entries)
            {
                dictionary.Add(name, get!(values));
            }

            return dictionary;
        };
    }

    /// <summary>Binds a list whose items each have their own source. The target can be an array, a List or an interface of one.</summary>
    private Func<PipelineValues, object?>? BindList(
        IReadOnlyList<StepInput> sources, Type target, string path, HashSet<int> dependencies)
    {
        var itemType = target == typeof(object) ? typeof(object)
            : target.IsArray ? target.GetElementType()!
            : target.IsGenericType && target.GetGenericArguments() is [var argument] ? argument
            : typeof(object);
        var listType = typeof(List<>).MakeGenericType(itemType);
        var asArray = target.IsAssignableFrom(itemType.MakeArrayType());
        if (!asArray && !target.IsAssignableFrom(listType))
        {
            _errors.Add($"In {path}: {target} is needed, which can't be given as a list.");
            return null;
        }

        var items = sources.Select((source, i) => Bind(source, itemType, $"{path}, item {i + 1}", dependencies)).ToArray();
        return values =>
        {
            var array = Array.CreateInstance(itemType, items.Length);
            for (var i = 0; i < items.Length; i++)
            {
                array.SetValue(items[i]!(values), i);
            }

            return asArray ? array : Activator.CreateInstance(listType, array);
        };
    }

    private int? FindStep(string stepId, string path, HashSet<int> dependencies)
    {
        // It can come from JSON, so it can be null.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (stepId is null || !_indexes.TryGetValue(stepId, out var index))
        {
            _errors.Add($"In {path}: there is no step '{stepId}'.");
            return null;
        }

        dependencies.Add(index);
        return index;
    }

    private void CheckForCycles(HashSet<int>[] dependencies, List<int>[] dependents)
    {
        // Set aside every step that waits for nothing, then whatever that frees, and so on.
        // Steps that are never freed can never start.
        var waitingFor = dependencies.Select(d => d.Count).ToArray();
        var free = new Queue<int>(Enumerable.Range(0, waitingFor.Length).Where(i => waitingFor[i] == 0));
        while (free.TryDequeue(out var index))
        {
            foreach (var dependent in dependents[index])
            {
                if (--waitingFor[dependent] == 0)
                {
                    free.Enqueue(dependent);
                }
            }
        }

        var stuck = definition.Steps.Where((_, i) => waitingFor[i] > 0).Select(s => $"'{s.Id}'").ToArray();
        if (stuck.Length > 0)
        {
            _errors.Add($"These steps can never start, because they wait for each other in a circle: {string.Join(", ", stuck)}.");
        }
    }
}
