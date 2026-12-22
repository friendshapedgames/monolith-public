using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Messages;

public delegate void MessageHandler<T>(PeerId sender, in T message) where T : INetMessage<T>;

public delegate void MalformedMessageHandler(PeerId sender, ushort messageId, string reason);

public delegate void UnhandledMessageHandler(PeerId sender, ushort messageId);

public delegate void UnauthorizedMessageHandler(PeerId sender, ushort messageId);

/// <summary>
///     Decides whether a message is processed at all, before it is decoded.
/// </summary>
public delegate bool MessageGate(PeerId sender, ushort messageId);

/// <summary>
///     Turns messages into transport payloads and back. Each payload is a two-byte message id followed by the
///     generated encoding of the message.
/// </summary>
/// <remarks>
///     Handlers run from inside <see cref="ITransport.Poll" />, on the same thread.
/// </remarks>
public sealed class MessageHub : IDisposable
{
    /// <summary>
    ///     Roughly one packet once transport overhead is counted. Bigger unreliable payloads get split, and losing any
    ///     piece loses the whole payload.
    /// </summary>
    public const int MaxUnreliablePayloadBytes = 1200;

    private readonly Dictionary<ushort, Registration> _registrations = new();
    private readonly ITransport _transport;
    private readonly NetWriter _writer = new(1024);

    public MessageHub(ITransport transport)
    {
        _transport = transport;
        _transport.PayloadReceived += OnPayloadReceived;
    }

    public void Dispose()
    {
        _transport.PayloadReceived -= OnPayloadReceived;
    }

    /// <summary>
    ///     A payload couldn't be decoded: truncated, a limit was broken, or there were leftover bytes. The message is
    ///     dropped. From a client, this is either a version mismatch or someone tampering.
    /// </summary>
    public event MalformedMessageHandler? MalformedMessage;

    /// <summary>
    ///     A well-formed header arrived for an id nobody has registered a handler for. The message is dropped.
    /// </summary>
    public event UnhandledMessageHandler? UnhandledMessage;

    /// <summary>
    ///     A <see cref="MessageAuthority.HostOnly" /> message arrived from someone other than the host. The message is
    ///     dropped. Only a tampered client sends these.
    /// </summary>
    public event UnauthorizedMessageHandler? UnauthorizedMessage;

    /// <summary>
    ///     Non-fatal problems on the sending side, such as an unreliable message too big for one packet.
    /// </summary>
    public event Action<string>? Warning;

    /// <summary>
    ///     Checked for every incoming payload, before decoding. Returning false drops it silently. The session uses this
    ///     to ignore everything but the handshake from peers that haven't joined yet.
    /// </summary>
    public MessageGate? Gate { get; set; }

    /// <summary>
    ///     Calls <paramref name="handler" /> for every <typeparamref name="T" /> that arrives. Dispose the result to stop.
    /// </summary>
    /// <param name="handler">Receives the sender and the decoded message.</param>
    /// <exception cref="InvalidOperationException">
    ///     A different message type with the same id is already registered.
    /// </exception>
    public IDisposable On<T>(MessageHandler<T> handler) where T : INetMessage<T>
    {
        if (!_registrations.TryGetValue(T.MessageId, out var registration))
        {
            registration = new Registration<T>();
            _registrations[T.MessageId] = registration;
        }

        if (registration is not Registration<T> typed)
        {
            throw new InvalidOperationException(
                $"Message id {T.MessageId} is used by both {registration.MessageType.FullName} and " +
                $"{typeof(T).FullName}. Ids must be unique across every assembly.");
        }

        typed.Add(handler);
        return new Subscription(() => typed.Remove(handler));
    }

    /// <returns>False if there is no open connection to <paramref name="to" />.</returns>
    /// <param name="to">Destination connection.</param>
    /// <param name="message">The message to send.</param>
    public bool Send<T>(PeerId to, in T message) where T : INetMessage<T>
    {
        var payload = Encode(message);
        return _transport.Send(to, payload, T.MessageDelivery);
    }

    /// <summary>
    ///     Sends to every connected peer: all clients when hosting, or just the host when a client.
    /// </summary>
    /// <returns>How many peers it was sent to.</returns>
    public int SendToAll<T>(in T message) where T : INetMessage<T>
    {
        return SendToAllExcept(null, message);
    }

    /// <summary>
    ///     Sends to every connected peer except one. The host uses this to pass a client's message on to the others.
    /// </summary>
    /// <param name="except">The peer to skip, or null to skip nobody.</param>
    /// <param name="message">The message to send.</param>
    /// <returns>How many peers it was sent to.</returns>
    public int SendToAllExcept<T>(PeerId? except, in T message) where T : INetMessage<T>
    {
        var payload = Encode(message);
        var sent = 0;
        foreach (var peer in _transport.ConnectedPeers)
        {
            if (peer != except && _transport.Send(peer, payload, T.MessageDelivery))
            {
                sent++;
            }
        }

        return sent;
    }

    /// <summary>
    ///     Encodes a message the same way <see cref="Send{T}" /> does, without sending it.
    /// </summary>
    public static byte[] Serialize<T>(in T message) where T : INetMessage<T>
    {
        var writer = new NetWriter();
        WriteWithHeader(writer, message);
        return writer.ToArray();
    }

    /// <summary>
    ///     Decodes a payload made by <see cref="Serialize{T}" /> or <see cref="Send{T}" />.
    /// </summary>
    /// <param name="payload">The whole payload, header included.</param>
    /// <param name="message">The decoded message, or default on failure.</param>
    /// <param name="failureReason">Why decoding failed, or null on success.</param>
    public static bool TryDeserialize<T>(ReadOnlySpan<byte> payload, out T message, out string? failureReason)
        where T : INetMessage<T>
    {
        var reader = new NetReader(payload);
        var id = reader.ReadFixedUInt16();
        if (!reader.Failed && id != T.MessageId)
        {
            reader.Fail($"Expected message id {T.MessageId} ({typeof(T).Name}) but found {id}");
        }

        return TryReadBody(ref reader, out message, out failureReason);
    }

    private ReadOnlySpan<byte> Encode<T>(in T message) where T : INetMessage<T>
    {
        _writer.Reset();
        WriteWithHeader(_writer, message);

        if (T.MessageDelivery != Delivery.Reliable && _writer.Length > MaxUnreliablePayloadBytes)
        {
            Warning?.Invoke(
                $"{typeof(T).Name} is {_writer.Length} bytes, over the {MaxUnreliablePayloadBytes} byte guideline " +
                $"for {T.MessageDelivery} messages");
        }

        return _writer.WrittenSpan;
    }

    private static void WriteWithHeader<T>(NetWriter writer, in T message) where T : INetMessage<T>
    {
        writer.WriteFixedUInt16(T.MessageId);
        message.Write(writer);
    }

    private static bool TryReadBody<T>(ref NetReader reader, out T message, out string? failureReason)
        where T : INetMessage<T>
    {
        message = T.Read(ref reader);
        if (!reader.Failed && reader.Remaining > 0)
        {
            reader.Fail($"{reader.Remaining} unexpected bytes after the end of {typeof(T).Name}");
        }

        if (reader.Failed)
        {
            message = default!;
            failureReason = reader.FailureReason;
            return false;
        }

        failureReason = null;
        return true;
    }

    private void OnPayloadReceived(PeerId from, ReadOnlySpan<byte> payload, byte lane)
    {
        var reader = new NetReader(payload);
        var id = reader.ReadFixedUInt16();
        if (reader.Failed)
        {
            MalformedMessage?.Invoke(from, 0, reader.FailureReason ?? "Missing header");
            return;
        }

        if (Gate != null && !Gate(from, id))
        {
            return;
        }

        if (!_registrations.TryGetValue(id, out var registration))
        {
            UnhandledMessage?.Invoke(from, id);
            return;
        }

        if (registration.Authority == MessageAuthority.HostOnly && !from.IsHost)
        {
            UnauthorizedMessage?.Invoke(from, id);
            return;
        }

        if (!registration.TryDispatch(from, ref reader, out var failureReason))
        {
            MalformedMessage?.Invoke(from, id, failureReason ?? "Unknown error");
        }
    }

    private abstract class Registration
    {
        public abstract Type MessageType { get; }

        public abstract MessageAuthority Authority { get; }

        public abstract bool TryDispatch(PeerId from, ref NetReader reader, out string? failureReason);
    }

    private sealed class Registration<T> : Registration where T : INetMessage<T>
    {
        // Replaced rather than mutated, so a handler can unsubscribe (or subscribe) during dispatch
        private MessageHandler<T>[] _handlers = Array.Empty<MessageHandler<T>>();

        public override Type MessageType => typeof(T);

        public override MessageAuthority Authority => T.Authority;

        public void Add(MessageHandler<T> handler)
        {
            _handlers = [.._handlers, handler];
        }

        public void Remove(MessageHandler<T> handler)
        {
            var index = Array.IndexOf(_handlers, handler);
            if (index >= 0)
            {
                _handlers = [.._handlers[..index], .._handlers[(index + 1)..]];
            }
        }

        public override bool TryDispatch(PeerId from, ref NetReader reader, out string? failureReason)
        {
            if (!TryReadBody<T>(ref reader, out var message, out failureReason))
            {
                return false;
            }

            foreach (var handler in _handlers)
            {
                handler(from, message);
            }

            return true;
        }
    }

    private sealed class Subscription : IDisposable
    {
        private Action? _unsubscribe;

        public Subscription(Action unsubscribe)
        {
            _unsubscribe = unsubscribe;
        }

        public void Dispose()
        {
            _unsubscribe?.Invoke();
            _unsubscribe = null;
        }
    }
}
