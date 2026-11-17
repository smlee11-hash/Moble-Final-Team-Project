using System.IO.Ports;
using System.Text;

namespace LineController;

internal interface IR2SerialLink
{
    void Write(string line);
    int Read(byte[] buffer);
}

internal sealed class R2SerialLink : IR2SerialLink, IDisposable
{
    private readonly SerialPort _port;

    public R2SerialLink(string portName, int baudRate)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Encoding = Encoding.UTF8,
            Handshake = Handshake.None,
            ReadTimeout = 100,
            WriteTimeout = 500,
        };

        try
        {
            _port.Open();
        }
        catch
        {
            _port.Dispose();
            throw;
        }
    }

    public void Write(string line) => _port.Write(line + "\n");

    public int Read(byte[] buffer)
    {
        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            // 아직 문장이 없으면 세션이 최종 제한 시간과 종료 요청을 확인한다.
            return 0;
        }
    }

    public void Dispose() => _port.Dispose();
}
