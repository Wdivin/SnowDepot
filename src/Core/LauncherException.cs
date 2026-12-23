namespace SnowDepot;

/// <summary>Ожидаемая ошибка с текстом, который можно показать пользователю.</summary>
public class LauncherException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Пользователь сам отказался продолжать: это не сбой.</summary>
public sealed class LaunchCanceledException(string message) : LauncherException(message);

/// <summary>Git ответил ошибкой; <see cref="RemoteUnavailable"/> означает, что сервер недоступен.</summary>
public sealed class GitException(string message, bool remoteUnavailable = false, Exception? inner = null)
    : Exception(message, inner)
{
    public bool RemoteUnavailable { get; } = remoteUnavailable;
}
