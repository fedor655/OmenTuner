namespace OmenTuner.Ui;

/// <summary>Fixed-size rolling buffer of samples backing the dashboard graphs.</summary>
public sealed class MetricHistory
{
    private readonly double?[] _buffer;
    private int _next;
    private int _count;

    public MetricHistory(int capacity = 240) => _buffer = new double?[capacity];

    public int Capacity => _buffer.Length;
    public int Count => _count;

    public void Add(double? value)
    {
        _buffer[_next] = value;
        _next = (_next + 1) % _buffer.Length;
        if (_count < _buffer.Length) _count++;
    }

    /// <summary>Samples in chronological order, oldest first.</summary>
    public double?[] Snapshot()
    {
        var result = new double?[_count];
        int start = (_next - _count + _buffer.Length) % _buffer.Length;
        for (int i = 0; i < _count; i++)
            result[i] = _buffer[(start + i) % _buffer.Length];
        return result;
    }

    public double? Latest => _count == 0 ? null : _buffer[(_next - 1 + _buffer.Length) % _buffer.Length];

    public double? Max
    {
        get
        {
            double? best = null;
            foreach (var v in _buffer)
                if (v.HasValue && (best is null || v > best)) best = v;
            return best;
        }
    }

    public double? Average
    {
        get
        {
            double sum = 0;
            int n = 0;
            foreach (var v in _buffer)
                if (v.HasValue) { sum += v.Value; n++; }
            return n == 0 ? null : sum / n;
        }
    }

    public void Clear()
    {
        Array.Clear(_buffer);
        _next = 0;
        _count = 0;
    }
}
