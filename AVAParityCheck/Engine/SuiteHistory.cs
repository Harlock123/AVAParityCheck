namespace AVAParityCheck.Engine;

/// <summary>
/// The undo history of a suite's setup: a snapshot of the suite per step. The window's edits and every agent's
/// changes go through it, so Ctrl+Z undoes either. Results aren't in it (they are re-run, not undone).
/// </summary>
public sealed class SuiteHistory
{
    private readonly List<(string Json, string Label)> _states = [];
    private int _index;
    private int _saved;

    public SuiteHistory(Suite start) => Reset(start);

    /// <summary>Raised after every change to the history (a step, undo, redo, reset).</summary>
    public event Action? Changed;

    public int Index => _index;

    public bool CanUndo => _index > 0;

    public bool CanRedo => _index < _states.Count - 1;

    public string? UndoLabel => CanUndo ? _states[_index].Label : null;

    public string? RedoLabel => CanRedo ? _states[_index + 1].Label : null;

    /// <summary>Whether the suite has changed since it was opened or saved.</summary>
    public bool IsDirty => _index != _saved;

    /// <summary>The names of the steps that can be undone, most recent first.</summary>
    public IReadOnlyList<string> Steps => _states.Take(_index + 1).Skip(1).Select(s => s.Label).Reverse().ToList();

    /// <summary>The suite now, as a fresh copy.</summary>
    public Suite Current => SuiteFile.FromJson(_states[_index].Json);

    public void Reset(Suite start)
    {
        _states.Clear();
        _states.Add((SuiteFile.ToJson(start), "Start"));
        _index = 0;
        _saved = 0;
        Changed?.Invoke();
    }

    /// <summary>Records <paramref name="after"/> as one step named <paramref name="label"/>; false if nothing changed.</summary>
    public bool Commit(Suite after, string label)
    {
        var json = SuiteFile.ToJson(after);
        if (json == _states[_index].Json) return false;
        _states.RemoveRange(_index + 1, _states.Count - _index - 1);
        if (_saved > _index) _saved = -1;
        _states.Add((json, label));
        _index++;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Records what's being looked at (the selected check) without a step of its own: it rides on the step it's in.</summary>
    public void Amend(Suite now) => _states[_index] = (SuiteFile.ToJson(now), _states[_index].Label);

    public Suite? Undo()
    {
        if (!CanUndo) return null;
        _index--;
        Changed?.Invoke();
        return Current;
    }

    public Suite? Redo()
    {
        if (!CanRedo) return null;
        _index++;
        Changed?.Invoke();
        return Current;
    }

    /// <summary>Folds the last <paramref name="steps"/> steps into one named <paramref name="label"/> (a batch).</summary>
    public void Squash(int steps, string label)
    {
        if (steps < 1 || steps > _index) return;
        var last = _states[_index].Json;
        var start = _index - steps + 1;
        _states.RemoveRange(start, _states.Count - start);
        _states.Add((last, label));
        _index = start;
        if (_saved > _index) _saved = -1;
        Changed?.Invoke();
    }

    /// <summary>Drops the steps that could be redone (after a failed batch is undone).</summary>
    public void ForgetRedo()
    {
        _states.RemoveRange(_index + 1, _states.Count - _index - 1);
        if (_saved > _index) _saved = -1;
        Changed?.Invoke();
    }

    public void MarkSaved()
    {
        _saved = _index;
        Changed?.Invoke();
    }
}
