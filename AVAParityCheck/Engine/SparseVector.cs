using System.Buffers.Binary;

namespace AVAParityCheck.Engine;

/// <summary>
/// A mostly-zero vector kept as its non-zero entries, indices ascending. A field's vector has a few dozen non-zero
/// buckets out of 512, so this is what each field of a record is stored as.
/// </summary>
public sealed class SparseVector
{
    public static SparseVector Empty { get; } = new(Array.Empty<ushort>(), Array.Empty<float>());

    public SparseVector(ushort[] indices, float[] values)
    {
        if (indices.Length != values.Length)
            throw new ArgumentException("A sparse vector needs as many values as indices.");
        Indices = indices;
        Values = values;
    }

    public ushort[] Indices { get; }
    public float[] Values { get; }

    /// <summary>A blank field: it has no trigrams, so it says nothing either way about a match.</summary>
    public bool IsEmpty => Indices.Length == 0;

    public static SparseVector FromDense(float[] dense)
    {
        int count = 0;
        foreach (var value in dense)
            if (value != 0)
                count++;
        if (count == 0)
            return Empty;
        var indices = new ushort[count];
        var values = new float[count];
        int k = 0;
        for (int d = 0; d < dense.Length; d++)
            if (dense[d] != 0)
            {
                indices[k] = (ushort)d;
                values[k++] = dense[d];
            }
        return new SparseVector(indices, values);
    }

    /// <summary>The dot product (the cosine, both being L2-normalized), clamped to [0, 1].</summary>
    public double Dot(SparseVector other)
    {
        float dot = 0;
        int i = 0, j = 0;
        var a = Indices;
        var b = other.Indices;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) dot += Values[i++] * other.Values[j++];
            else if (a[i] < b[j]) i++;
            else j++;
        }
        return float.IsFinite(dot) ? Math.Clamp(dot, 0d, 1d) : 0d;
    }

    /// <summary>
    /// A 64-bit hash of the exact entries: two fields with the same cleaned value (or, encoded by sound, the same
    /// codes) have the same vector and so the same fingerprint. Blocking groups records by it.
    /// </summary>
    public ulong Fingerprint()
    {
        const ulong offset = 14695981039346656037UL, prime = 1099511628211UL;   // FNV-1a
        ulong hash = offset;
        for (int k = 0; k < Indices.Length; k++)
        {
            hash = (hash ^ Indices[k]) * prime;
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(Values[k])) * prime;
        }
        return hash;
    }
}
