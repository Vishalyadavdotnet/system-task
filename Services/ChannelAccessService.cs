using Microsoft.EntityFrameworkCore;
using SRAAS.Api.Data;
using SRAAS.Api.Entities;

namespace SRAAS.Api.Services;

public enum ChannelAccessResult
{
    Allowed,
    NotFound,
    Forbidden
}

/// <summary>
/// Centralizes tenant scoping and private-channel membership checks across endpoints.
/// </summary>
public interface IChannelAccessService
{
    Task<(ChannelAccessResult Status, Channel? Channel)> GetAuthorizedChannelAsync(
        Guid channelId,
        Guid orgId,
        Guid memberId,
        bool isAdmin,
        CancellationToken ct = default);

    Task<bool> CanAccessAsync(
        Channel channel,
        Guid memberId,
        bool isAdmin,
        CancellationToken ct = default);

    IQueryable<Channel> QueryAccessibleChannels(
        Guid appId,
        Guid orgId,
        Guid memberId,
        bool isAdmin,
        Guid? deviceId = null);
}

public class ChannelAccessService : IChannelAccessService
{
    private readonly SraasDbContext _db;

    public ChannelAccessService(SraasDbContext db)
    {
        _db = db;
    }

    public async Task<(ChannelAccessResult Status, Channel? Channel)> GetAuthorizedChannelAsync(
        Guid channelId,
        Guid orgId,
        Guid memberId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        var channel = await _db.Channels
            .FirstOrDefaultAsync(c => c.Id == channelId && c.OrgId == orgId, ct);

        if (channel == null)
            return (ChannelAccessResult.NotFound, null);

        var allowed = await CanAccessAsync(channel, memberId, isAdmin, ct);
        return allowed
            ? (ChannelAccessResult.Allowed, channel)
            : (ChannelAccessResult.Forbidden, channel);
    }

    public async Task<bool> CanAccessAsync(
        Channel channel,
        Guid memberId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        if (!channel.IsPrivate || isAdmin)
            return true;

        return await _db.ChannelMembers.AnyAsync(
            cm => cm.ChannelId == channel.Id && cm.OrgMemberId == memberId, ct);
    }

    public IQueryable<Channel> QueryAccessibleChannels(
        Guid appId,
        Guid orgId,
        Guid memberId,
        bool isAdmin,
        Guid? deviceId = null)
    {
        return _db.Channels.Where(c =>
            c.AppId == appId
            && c.OrgId == orgId
            && (!deviceId.HasValue || c.DeviceId == deviceId.Value)
            && (isAdmin || !c.IsPrivate || _db.ChannelMembers.Any(cm => cm.ChannelId == c.Id && cm.OrgMemberId == memberId)));
    }
}
