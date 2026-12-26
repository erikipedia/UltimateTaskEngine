namespace UltimateTaskEngine;

/// <summary>Passes each message to the handler for its type.</summary>
internal sealed class MessageRouter
{
    private readonly Dictionary<Type, Action<WorkerMessage>> _handlers = [];

    public MessageRouter On<TMessage>(Action<TMessage> handler)
        where TMessage : WorkerMessage
    {
        _handlers.Add(typeof(TMessage), message => handler((TMessage)message));
        return this;
    }

    /// <exception cref="InvalidDataException">Nothing here handles such a message.</exception>
    public void Handle(WorkerMessage message)
    {
        if (!_handlers.TryGetValue(message.GetType(), out var handler))
        {
            throw new InvalidDataException($"A {message.GetType().Name} message isn't expected here.");
        }

        handler(message);
    }
}
