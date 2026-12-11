namespace SRAAS.Api.Helpers;

/// <summary>
/// Normalizes pagination query parameters and emits standard pagination response headers.
/// </summary>
public static class PaginationHelper
{
    public static (int Page, int PageSize, int Skip) Normalize(
        int page,
        int pageSize,
        int defaultSize = 50,
        int maxSize = 100)
    {
        var normalizedPage = Math.Max(1, page);
        var normalizedSize = pageSize <= 0 ? defaultSize : Math.Clamp(pageSize, 1, maxSize);
        var skip = (normalizedPage - 1) * normalizedSize;
        return (normalizedPage, normalizedSize, skip);
    }

    public static void ApplyPageHeaders(HttpResponse response, int page, int pageSize, int totalCount)
    {
        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling((double)totalCount / pageSize);
        response.Headers["X-Page"] = page.ToString();
        response.Headers["X-Page-Size"] = pageSize.ToString();
        response.Headers["X-Total-Count"] = totalCount.ToString();
        response.Headers["X-Total-Pages"] = totalPages.ToString();
        response.Headers["X-Has-More"] = (page * pageSize < totalCount).ToString().ToLowerInvariant();
    }

    public static void ApplyCursorHeaders(HttpResponse response, int limit, bool hasMore, Guid? nextCursor)
    {
        response.Headers["X-Page-Size"] = limit.ToString();
        response.Headers["X-Has-More"] = hasMore.ToString().ToLowerInvariant();
        if (nextCursor.HasValue)
            response.Headers["X-Next-Cursor"] = nextCursor.Value.ToString();
    }
}
