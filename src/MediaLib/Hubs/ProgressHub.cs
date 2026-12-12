using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace MediaLib.Hubs;

[Authorize]
public sealed class ProgressHub : Hub
{
    public async Task Subscribe(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId) || taskId.Length > 64) throw new HubException("无效的任务标识");
        await Groups.AddToGroupAsync(Context.ConnectionId, "task:" + taskId);
    }

    public async Task Unsubscribe(string taskId) => await Groups.RemoveFromGroupAsync(Context.ConnectionId, "task:" + taskId);
}
