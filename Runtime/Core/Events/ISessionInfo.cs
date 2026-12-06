namespace AroAro.DataCore.Session
{
    /// <summary>
    /// The identity of a session, as event arguments report it. Lets Core raise session events
    /// without depending on the session implementation (which needs DataFrame support).
    /// </summary>
    public interface ISessionInfo
    {
        string Id { get; }

        string Name { get; }
    }
}
