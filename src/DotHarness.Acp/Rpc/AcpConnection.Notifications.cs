using System.Text.Json;

namespace DotHarness.Acp.Rpc;

public sealed partial class AcpConnection
{
    private readonly Dictionary<string, Task> _notificationTails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _updateTails = new(StringComparer.Ordinal);

    private void QueueNotification(string method, JsonElement parameters)
    {
        var session = RpcEnvelope.GetSessionId(parameters);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? previous = null;
        lock (_gate)
        {
            if (_closed is not null)
                return;
            if (session is not null)
            {
                previous = _notificationTails.GetValueOrDefault(session);
                _notificationTails[session] = done.Task;
                if (method == "session/update")
                    _updateTails[session] = done.Task;
            }
        }

        Admit(() => RunNotificationAsync(method, parameters, session, previous, done));
    }

    private async Task RunNotificationAsync(
        string method, JsonElement parameters, string? session, Task? previous, TaskCompletionSource done)
    {
        try
        {
            if (previous is not null)
                await previous.WaitAsync(_lifetime).ConfigureAwait(false);
            _lifetime.ThrowIfCancellationRequested();
            await _dispatcher.DispatchNotificationAsync(method, DispatchParameters(method, parameters), _lifetime)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            ReportNotificationError(error);
        }
        finally
        {
            lock (_gate)
            {
                if (session is not null)
                {
                    if (_notificationTails.GetValueOrDefault(session) == done.Task)
                        _notificationTails.Remove(session);
                    if (_updateTails.GetValueOrDefault(session) == done.Task)
                        _updateTails.Remove(session);
                }
                done.TrySetResult();
            }
        }
    }

    private void ReportNotificationError(Exception error)
    {
        try
        {
            _options.NotificationError?.Invoke(error);
        }
        catch
        {
            // Observers cannot terminate the connection.
        }
    }
}
