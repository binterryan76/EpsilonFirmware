using EpsilonCore.Engine;
using EpsilonCore.Machines;
using System.Diagnostics;
using System.IO.Ports;
using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Communication;

/// <summary>
/// Communicator for a microcontroller board using a <see cref="SerialPort"/> (USB CDC or UART). It only moves bytes:
/// framing, the link and messages are handled by the engine.
/// </summary>
public class SerialCommunicator : ICommunicator
{
    /// <summary>
    /// Bits on the wire per byte: 8 data bits, a start bit and a stop bit.
    /// </summary>
    private const int BITS_PER_BYTE = 10;

    /// <summary>
    /// The serial port, reopened after a lost connection.
    /// </summary>
    private readonly SerialPort serialPort = new();

    /// <summary>
    /// Held while connecting, disconnecting or writing. The I/O thread's first send connects the port itself, possibly
    /// while <see cref="EpsilonEngine.AddCommunicator"/> connects it on the caller's thread, and an emergency stop
    /// writes from the caller's thread; without it one thread could reconfigure a port the other is opening, or
    /// interleave writes. Reentrant, so <see cref="Send"/> can connect while holding it.
    /// </summary>
    private readonly Lock portLock = new();

    /// <summary>
    /// Text the port's name contains.
    /// </summary>
    private readonly string portNameIncludeString;

    /// <summary>
    /// True while the port is open. Written under <see cref="portLock"/>.
    /// </summary>
    private bool connected = false;

    /// <summary>
    /// True once the port's event handlers are attached, which happens only once.
    /// </summary>
    private bool handlersAttached = false;

    /// <summary>
    /// Creates a new instance of <see cref="SerialCommunicator"/>.
    /// </summary>
    /// <param name="name"><inheritdoc cref="IEntity.Name"/></param>
    /// <param name="baudRate">Baud rate of the UART connection (ignored by USB CDC).</param>
    /// <param name="portNameIncludeString">Text the COM port's name contains.</param>
    /// <param name="machineId"><inheritdoc cref="ICommunicator.MachineId"/></param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public SerialCommunicator(
        string name,
        uint baudRate,
        string portNameIncludeString,
        uint machineId)
    {
        Name = name;
        BaudRate = baudRate;
        this.portNameIncludeString = portNameIncludeString;
        MachineId = machineId;
    }

    /// <inheritdoc/>
    public override event EventHandler<byte[]>? BytesReceived;

    /// <summary>
    /// Baud rate of the UART connection.
    /// </summary>
    public uint BaudRate { get; }

    /// <summary>
    /// Enough for a full window of frames to go out and the ack to come back on a UART, and at least 20 ms for USB's
    /// scheduling.
    /// </summary>
    public override Duration ResendTimeout
    {
        get
        {
            double frameSeconds = (double)Framing.MAX_ENCODED_LENGTH * BITS_PER_BYTE / Math.Max(1u, BaudRate);
            return Duration.FromSeconds(Math.Max(0.02, (4 * frameSeconds) + 0.01));
        }
    }

    /// <inheritdoc/>
    public override bool Connect()
    {
        lock (portLock)
            return ConnectLocked();
    }

    /// <summary>
    /// Opens the port unless it is open already. Called with <see cref="portLock"/> held.
    /// </summary>
    /// <returns>True if the port is open.</returns>
    private bool ConnectLocked()
    {
        if (connected)
            return true;
        try
        {
            SetPortName(portNameIncludeString);
            serialPort.BaudRate = (int)BaudRate;
            serialPort.DataBits = 8;
            serialPort.StopBits = StopBits.One;
            serialPort.ReadTimeout = 500;
            serialPort.WriteTimeout = 500;
            serialPort.DtrEnable = true; // Essential for many CDC devices
            serialPort.RtsEnable = true; // Often required to clear the device
            serialPort.Open();

            // The same port object is reopened after a lost connection, so the handlers are attached only once.
            if (!handlersAttached)
            {
                handlersAttached = true;
                serialPort.DataReceived += (sender, e) => ReadAvailable();

                // Corrupted or lost bytes fail the frame's CRC, and the link asks for a resend.
                serialPort.ErrorReceived += (sender, e) => Debug.WriteLine($"Serial error on {serialPort.PortName}: {e.EventType}");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not open a serial port containing '{portNameIncludeString}': {ex.Message}");
            return false;
        }

        connected = true;
        return true;
    }

    /// <inheritdoc/>
    public override void Disconnect()
    {
        lock (portLock)
        {
            if (!connected)
                return;

            connected = false;
            serialPort.Close();
        }
    }

    /// <inheritdoc/>
    public override bool Send(ReadOnlySpan<byte> bytes)
    {
        // An emergency stop is sent from the caller's thread while the I/O thread sends everything else, so writes must
        // not interleave, and a send that connects must not race another thread connecting.
        lock (portLock)
        {
            if (!ConnectLocked())
                return false;
            try
            {
                serialPort.BaseStream.Write(bytes);
                serialPort.BaseStream.Flush();
            }
            catch (Exception ex)
            {
                // The device was probably unplugged. Close the port so the next send tries to reconnect.
                Debug.WriteLine($"Error writing to serial port - {serialPort.PortName}: {ex.Message}");
                try { Disconnect(); } catch (Exception) { connected = false; }
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Finds the port whose name contains the given text.
    /// </summary>
    /// <param name="portNameIncludeString">Text the port's name contains.</param>
    /// <exception cref="IOException">No port's name contains it.</exception>
    private void SetPortName(string portNameIncludeString)
    {
        string? serialPortName = SerialPort.GetPortNames().LastOrDefault(portName => portName.Contains(portNameIncludeString));
        if (string.IsNullOrEmpty(serialPortName))
            throw new IOException($"No port names contain {portNameIncludeString}.");

        serialPort.PortName = serialPortName;
    }

    /// <summary>
    /// Reads every byte available and raises <see cref="BytesReceived"/> with them. Runs on the port's receive thread.
    /// </summary>
    private void ReadAvailable()
    {
        try
        {
            int available = serialPort.BytesToRead;
            if (available <= 0)
                return;
            byte[] bytes = new byte[available];
            int read = serialPort.Read(bytes, 0, available);
            if (read > 0)
                BytesReceived?.Invoke(this, read == available ? bytes : bytes[..read]);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            Debug.WriteLine($"Error reading from serial port - {serialPort.PortName}: {ex.Message}");
        }
    }
}
