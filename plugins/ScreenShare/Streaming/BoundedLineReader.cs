using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Streaming;

/// <summary>
/// 从网络流按行读取 UTF-8 文本（以 <c>\n</c> 结尾，去掉行尾的 <c>\r</c>）。
/// 与 <see cref="StreamReader.ReadLineAsync(CancellationToken)"/> 不同，单行超过 <see cref="MaxLineBytes"/> 时抛出
/// <see cref="InvalidDataException"/>：对方持续发送不含换行的数据也不会让本端无限缓存、耗尽内存。
/// </summary>
public sealed class BoundedLineReader
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private byte[] _line = new byte[256];
    private int _lineLength;
    private int _start;
    private int _end;

    public BoundedLineReader(Stream stream, int maxLineBytes, int bufferSize = 8192)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 16);
        _stream = stream;
        MaxLineBytes = maxLineBytes;
        _buffer = new byte[bufferSize];
    }

    /// <summary>单行（不含换行符）的最大字节数。</summary>
    public int MaxLineBytes { get; }

    private string LineTooLongMessage => Tr($"单行消息超过 {MaxLineBytes} 字节。", $"A message line is longer than {MaxLineBytes} bytes.");

    /// <summary>读取下一行；连接关闭且没有剩余数据时返回 null（最后一行没有换行符时照常返回）。</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken ct = default)
    {
        _lineLength = 0;
        while (true)
        {
            if (_start < _end)
            {
                int idx = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                int take = (idx >= 0 ? idx : _end) - _start;
                Append(_buffer.AsSpan(_start, take));
                if (idx >= 0)
                {
                    _start = idx + 1;
                    return Decode();
                }
                _start = _end = 0;
            }

            int n = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return _lineLength == 0 ? null : Decode();
            }
            _start = 0;
            _end = n;
        }
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }
        // 行尾的 \r 不计入上限（解码时去掉）
        if ((long)_lineLength + data.Length > MaxLineBytes + 1L)
        {
            throw new InvalidDataException(LineTooLongMessage);
        }
        if (_lineLength + data.Length > _line.Length)
        {
            int size = Math.Max(_line.Length * 2, _lineLength + data.Length);
            Array.Resize(ref _line, (int)Math.Min(size, MaxLineBytes + 1L));
        }
        data.CopyTo(_line.AsSpan(_lineLength));
        _lineLength += data.Length;
    }

    private string Decode()
    {
        int length = _lineLength;
        if (length > 0 && _line[length - 1] == (byte)'\r')
        {
            length--;
        }
        if (length > MaxLineBytes)
        {
            throw new InvalidDataException(LineTooLongMessage);
        }
        var text = Utf8.GetString(_line, 0, length);
        _lineLength = 0;
        // 长消息（例如光标形状）读完后不长期占用大缓冲区
        if (_line.Length > 64 * 1024)
        {
            _line = new byte[256];
        }
        return text;
    }
}
