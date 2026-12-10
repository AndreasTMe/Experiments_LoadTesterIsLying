namespace Service.Endpoints;

// GET /work: hashes a fixed buffer, so each request costs real CPU and the baseline isn't all network.
internal sealed class WorkEndpoint
{
    private readonly byte[] _buffer;

    public WorkEndpoint(ServiceOptions options)
    {
        _buffer = new byte[options.WorkBufferBytes];
        for (var i = 0; i < _buffer.Length; i++)
        {
            _buffer[i] = (byte)i;
        }
    }

    public string Handle()
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(_buffer, hash);
        return Convert.ToHexString(hash);
    }
}
