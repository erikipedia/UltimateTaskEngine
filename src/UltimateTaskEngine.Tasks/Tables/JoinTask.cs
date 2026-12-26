namespace UltimateTaskEngine.Tasks;

/// <summary>Which rows a join returns.</summary>
public enum JoinKind
{
    /// <summary>Only rows that match.</summary>
    Inner,

    /// <summary>Also the left rows without a match.</summary>
    Left,

    /// <summary>Also the right rows without a match.</summary>
    Right,

    /// <summary>Also the rows without a match from both sides.</summary>
    Full,

    /// <summary>Only the left rows without a match, with only the left columns.</summary>
    Exclude,

    /// <summary>Only the left rows with a match, once each and with only the left columns (SQL <c>EXISTS</c>).</summary>
    Exists,
}

/// <summary>What a join does if a left row matches several right rows.</summary>
public enum SeveralMatches
{
    /// <summary>Return one row for each of them.</summary>
    All,

    /// <summary>Use only the first, in the right table's order, as Excel's <c>VLOOKUP</c> does. The others don't count as unmatched.</summary>
    First,

    /// <summary>Fail, and say which key it is.</summary>
    Fail,
}

/// <summary>A pair of columns that must be equal.</summary>
/// <param name="Left">The column's name in the left table.</param>
/// <param name="Right">The column's name in the right table. Leave out if it's the same.</param>
public sealed record JoinKey(string Left, string? Right = null);

/// <summary>Input for <see cref="JoinTask"/>.</summary>
/// <param name="Left">The left table.</param>
/// <param name="Right">The right table.</param>
/// <param name="On">The columns that must be equal.</param>
/// <param name="Kind">Which rows to return.</param>
/// <param name="IgnoreCase">Whether capital and small letters count as the same.</param>
/// <param name="RightPrefix">What to put before a right column's name if the left table has a column with that name.</param>
/// <param name="Several">What to do if a left row matches several right rows. Several left rows may always match the same right row.</param>
public sealed record JoinInput(
    Table Left,
    Table Right,
    IReadOnlyList<JoinKey> On,
    JoinKind Kind = JoinKind.Inner,
    bool IgnoreCase = false,
    string RightPrefix = "right_",
    SeveralMatches Several = SeveralMatches.All);

/// <summary>Combines the rows of two tables that have the same values in given columns.</summary>
/// <remarks>
/// The result has the left columns, then the right columns without the ones that were matched on. As in SQL,
/// null doesn't match anything. Rows are in the left table's order, followed by right rows without a match.
/// </remarks>
[TaskType("table.join")]
public sealed class JoinTask : ITask<JoinInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(JoinInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (left, right) = (input.Left, input.Right);
        var keys = FindKeys(input);
        var others = Enumerable.Range(0, right.Columns.Count).Except(keys.Select(k => k.Right)).ToArray();

        // The right rows by key, each with whether it found a match.
        var matches = new Dictionary<object?[], List<int>>(new CellsComparer(input.IgnoreCase));
        for (var i = 0; i < right.Rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object?[] key = [.. keys.Select(k => right.Rows[i][k.Right])];
            if (Array.TrueForAll(key, cell => cell is not null))
            {
                if (!matches.TryGetValue(key, out var found))
                {
                    matches.Add(key, found = []);
                }

                found.Add(i);
            }
        }

        var matched = new bool[right.Rows.Count];
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var row in left.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = matches.GetValueOrDefault([.. keys.Select(k => row[k.Left])]);
            if (input.Kind is JoinKind.Exclude or JoinKind.Exists)
            {
                if (found is null == (input.Kind == JoinKind.Exclude))
                {
                    rows.Add(row);
                }

                continue;
            }

            if (found is { Count: > 1 } && input.Several == SeveralMatches.Fail)
            {
                var key = string.Join(", ", keys.Select(k => $"{left.Columns[k.Left].Name} '{Cell.Shorten(row[k.Left])}'"));
                throw new InvalidDataException($"{found.Count} rows of the right table match {key}, and at most one may.");
            }

            for (var i = 0; i < (found?.Count ?? 0); i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = found![i];
                matched[index] = true;
                if (i == 0 || input.Several == SeveralMatches.All)
                {
                    rows.Add([.. row, .. others.Select(o => right.Rows[index][o])]);
                }
            }

            if (found is null && input.Kind is JoinKind.Left or JoinKind.Full)
            {
                rows.Add([.. row, .. new object?[others.Length]]);
            }
        }

        if (input.Kind is JoinKind.Exclude or JoinKind.Exists)
        {
            return Task.FromResult(Table.FromChecked(left.Columns, rows));
        }

        if (input.Kind is JoinKind.Right or JoinKind.Full)
        {
            for (var i = 0; i < matched.Length; i++)
            {
                if (!matched[i])
                {
                    // The matched columns appear once, under their left names, so they're filled in from the right.
                    var row = new object?[left.Columns.Count + others.Length];
                    foreach (var (leftKey, rightKey) in keys)
                    {
                        row[leftKey] = right.Rows[i][rightKey];
                    }

                    for (var o = 0; o < others.Length; o++)
                    {
                        row[left.Columns.Count + o] = right.Rows[i][others[o]];
                    }

                    rows.Add(row);
                }
            }
        }

        var added = others.Select(o => right.Columns[o])
            .Select(c => left.TryIndexOf(c.Name) is null ? c : c with { Name = input.RightPrefix + c.Name });
        return Task.FromResult(Table.FromChecked([.. left.Columns, .. added], rows));
    }

    private static (int Left, int Right)[] FindKeys(JoinInput input)
    {
        if (input.On.Count == 0)
        {
            throw new ArgumentException("A join needs at least one pair of columns to match on.");
        }

        if (!Enum.IsDefined(input.Kind))
        {
            throw new ArgumentException($"Unknown join kind {input.Kind}.");
        }

        if (!Enum.IsDefined(input.Several))
        {
            throw new ArgumentException($"Unknown choice {input.Several} for several matches.");
        }

        var keys = input.On.Select(k => (Left: input.Left.IndexOf(k.Left), Right: input.Right.IndexOf(k.Right ?? k.Left))).ToArray();
        foreach (var (left, right) in keys)
        {
            var (a, b) = (input.Left.Columns[left], input.Right.Columns[right]);
            if (a.Type != b.Type)
            {
                throw new ArgumentException(
                    $"Can't match '{a.Name}' ({a.Type}) with '{b.Name}' ({b.Type}). Convert one of them with table.select first.");
            }
        }

        return keys.DistinctBy(k => k.Left).Count() == keys.Length && keys.DistinctBy(k => k.Right).Count() == keys.Length
            ? keys
            : throw new ArgumentException("A join can't match on the same column twice.");
    }
}
