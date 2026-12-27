namespace TokenScope.Core.Analytics.Joint;

internal enum LpStatus { Optimal, Infeasible, Unbounded, Unresolved }

internal sealed record LpResult(LpStatus Status, Q Exact, JointProof Proof)
{
    internal double Value => Status == LpStatus.Unbounded ? double.PositiveInfinity :
        Status == LpStatus.Optimal ? Exact.ToDouble() : double.NaN;
}

// Two-phase revised primal simplex. Only B^-1 and the current basic values
// change at a pivot; slack columns are implicit. The sparse inverse is reused
// between projection queries. Exact rational basis arithmetic is also the
// near-zero path: no epsilon decides feasibility, optimality or ties.
internal sealed class Simplex
{
    private readonly int _n, _m, _aux;
    private readonly IReadOnlyList<LinearRow> _rows;
    private readonly Dictionary<int, Q>[] _columns, _inverse;
    private readonly Q[] _rhs, _columnScale, _rowScale;
    private readonly int[] _basis;
    private readonly bool[] _basic;
    private readonly LpResult? _failure;

    internal static LpResult Maximize(IReadOnlyList<LinearRow> rows, double[] objective) =>
        new Simplex(rows, objective.Length).Maximize(Array.ConvertAll(objective, Q.From));

    internal Simplex(IReadOnlyList<LinearRow> rows, int size)
    {
        _rows = rows;
        _n = size;
        _m = rows.Count;
        _aux = _m + _n;
        _rhs = new Q[_m];
        _basis = new int[_m];
        _basic = new bool[_aux + 1];
        _inverse = new Dictionary<int, Q>[_m];
        _columns = new Dictionary<int, Q>[_n];
        _columnScale = new Q[_n];
        _rowScale = new Q[_m];
        for (var j = 0; j < _n; j++) _columns[j] = [];
        foreach (var row in rows)
            foreach (var (j, v) in row.Terms)
                if (v.Abs() > _columnScale[j]) _columnScale[j] = v.Abs();
        for (var j = 0; j < _n; j++)
            if (_columnScale[j].Sign == 0) _columnScale[j] = 1;
        var start = -1;
        for (var i = 0; i < _m; i++)
        {
            var row = rows[i];
            _basis[i] = _n + i;
            _basic[_basis[i]] = true;
            _inverse[i] = new() { [i] = 1 };
            var norm = row.B.Abs();
            foreach (var (j, v) in row.Terms)
            {
                var scale = v.Abs() / _columnScale[j];
                if (scale > norm) norm = scale;
            }
            if (norm.Sign == 0) norm = 1;
            _rowScale[i] = norm;
            foreach (var (j, v) in row.Terms)
                if (v.Sign != 0) _columns[j][i] = v / (_columnScale[j] * norm);
            _rhs[i] = row.B / norm;
            if (_rhs[i].Sign < 0 && (start < 0 || _rhs[i] < _rhs[start])) start = i;
        }
        if (start < 0) return;
        // Minimise one common artificial violation. The negative optimum
        // of its negation yields the separating multipliers in phase I.
        Pivot(start, _aux, Enumerable.Repeat<Q>(-1, _m).ToArray());
        var phase = Optimize(new Q[_n], true);
        var auxRow = Array.IndexOf(_basis, _aux);
        if (auxRow < 0) return;
        if (_rhs[auxRow].Sign > 0)
        {
            _failure = Certificate.Verify(_rows, new Q[_n], LpStatus.Infeasible, [], [], Unscale(phase.Prices));
            return;
        }
        // Replace a basic zero artificial by a nonbasic slack, at zero step.
        var col = _inverse[auxRow].Keys.First(k => !_basic[_n + k]);
        Pivot(auxRow, _n + col, Direction(_n + col));
    }

    internal LpResult Maximize(Q[] objective)
    {
        if (_failure is not null) return _failure;
        var cost = new Q[_n];
        for (var i = 0; i < _n; i++) cost[i] = objective[i] / _columnScale[i];
        var (prices, entering, direction) = Optimize(cost, false);
        var x = new Q[_n];
        var ray = entering < 0 ? Array.Empty<Q>() : new Q[_n];
        if (entering >= 0 && entering < _n) ray[entering] = 1 / _columnScale[entering];
        for (var i = 0; i < _m; i++)
        {
            var j = _basis[i];
            if (j >= _n) continue;
            x[j] = _rhs[i] / _columnScale[j];
            if (entering >= 0) ray[j] = -direction[i] / _columnScale[j];
        }
        return entering >= 0
            ? Certificate.Verify(_rows, objective, LpStatus.Unbounded, x, ray, [])
            : Certificate.Verify(_rows, objective, LpStatus.Optimal, x, [], Unscale(prices));
    }

    private Q[] Unscale(Dictionary<int, Q> prices)
    {
        var dual = new Q[_m];
        foreach (var (i, value) in prices) dual[i] = value / _rowScale[i];
        return dual;
    }

    private (Dictionary<int, Q> Prices, int Enter, Q[] Direction) Optimize(Q[] cost, bool phaseOne)
    {
        while (true)
        {
            var prices = new Dictionary<int, Q>();
            for (var i = 0; i < _m; i++)
            {
                var j = _basis[i];
                var c = j < _n ? cost[j] : j == _aux && phaseOne ? -1 : 0;
                if (c.Sign == 0) continue;
                foreach (var (k, value) in _inverse[i]) LinearRow.Add(prices, k, c * value);
            }
            // Bland's index rule for both entering and ratio-test ties.
            var entering = -1;
            for (var j = 0; j < _n; j++)
                if (!_basic[j] && Dot(prices, _columns[j]) < cost[j]) { entering = j; break; }
            if (entering < 0)
                foreach (var (j, p) in prices)
                    if (p.Sign < 0 && !_basic[_n + j] && (entering < 0 || _n + j < entering))
                        entering = _n + j;
            if (entering < 0) return (prices, -1, []);
            var direction = Direction(entering);
            var leave = -1;
            Q step = 0;
            for (var i = 0; i < _m; i++)
            {
                if (direction[i].Sign <= 0) continue;
                var ratio = _rhs[i] / direction[i];
                if (leave < 0 || ratio < step || ratio.CompareTo(step) == 0 && _basis[i] < _basis[leave])
                {
                    step = ratio;
                    leave = i;
                }
            }
            if (leave < 0) return (prices, entering, direction);
            Pivot(leave, entering, direction);
        }
    }

    private Q[] Direction(int column)
    {
        var direction = new Q[_m];
        for (var i = 0; i < _m; i++)
            direction[i] = column < _n ? Dot(_inverse[i], _columns[column])
                : _inverse[i].GetValueOrDefault(column - _n);
        return direction;
    }

    private static Q Dot(Dictionary<int, Q> a, Dictionary<int, Q> b)
    {
        if (a.Count > b.Count) (a, b) = (b, a);
        Q sum = 0;
        foreach (var (i, v) in a)
            if (b.TryGetValue(i, out var w)) sum += v * w;
        return sum;
    }

    private void Pivot(int leave, int enter, Q[] direction)
    {
        var pivot = _inverse[leave];
        var factor = direction[leave];
        _rhs[leave] /= factor;
        foreach (var j in pivot.Keys) pivot[j] /= factor;
        for (var i = 0; i < _m; i++)
        {
            if (i == leave || direction[i].Sign == 0) continue;
            _rhs[i] -= direction[i] * _rhs[leave];
            foreach (var (j, v) in pivot) LinearRow.Add(_inverse[i], j, -direction[i] * v);
        }
        _basic[_basis[leave]] = false;
        _basis[leave] = enter;
        _basic[enter] = true;
    }
}
