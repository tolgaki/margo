namespace Margo.Cloud.Core;

/// <summary>
/// The route table or a message is malformed; nothing is changed. Python: <c>instances.RouteError</c>,
/// a <c>ValueError</c>, hence an <see cref="ArgumentException"/> here.
/// </summary>
public sealed class RouteException : ArgumentException
{
    public RouteException()
    {
    }

    public RouteException(string message)
        : base(message)
    {
    }

    public RouteException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
