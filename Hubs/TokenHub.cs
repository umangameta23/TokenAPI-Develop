using Microsoft.AspNetCore.SignalR;

namespace TokenFlow.Api.Hubs;

public sealed class TokenHub : Hub
{
    public Task JoinTenant(Guid tenantId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, $"tenant:{tenantId}");

    public Task LeaveTenant(Guid tenantId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, $"tenant:{tenantId}");
}