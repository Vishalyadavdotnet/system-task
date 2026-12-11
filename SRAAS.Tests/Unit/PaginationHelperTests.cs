using Microsoft.AspNetCore.Http;
using SRAAS.Api.Helpers;

namespace SRAAS.Tests.Unit;

public class PaginationHelperTests
{
    [Theory]
    [InlineData(0, 0, 1, 50, 0)]
    [InlineData(-5, 25, 1, 25, 0)]
    [InlineData(2, 200, 2, 100, 100)]
    [InlineData(3, 25, 3, 25, 50)]
    public void Normalize_ClampsInvalidInputs_AndComputesSkip(
        int page, int pageSize, int expectedPage, int expectedSize, int expectedSkip)
    {
        var (normalizedPage, normalizedSize, skip) = PaginationHelper.Normalize(page, pageSize);

        Assert.Equal(expectedPage, normalizedPage);
        Assert.Equal(expectedSize, normalizedSize);
        Assert.Equal(expectedSkip, skip);
    }

    [Fact]
    public void ApplyPageHeaders_SetsExpectedPaginationHeaders()
    {
        var ctx = new DefaultHttpContext();
        PaginationHelper.ApplyPageHeaders(ctx.Response, page: 1, pageSize: 20, totalCount: 45);

        Assert.Equal("1", ctx.Response.Headers["X-Page"].ToString());
        Assert.Equal("20", ctx.Response.Headers["X-Page-Size"].ToString());
        Assert.Equal("45", ctx.Response.Headers["X-Total-Count"].ToString());
        Assert.Equal("3", ctx.Response.Headers["X-Total-Pages"].ToString());
        Assert.Equal("true", ctx.Response.Headers["X-Has-More"].ToString());

        var lastCtx = new DefaultHttpContext();
        PaginationHelper.ApplyPageHeaders(lastCtx.Response, page: 3, pageSize: 20, totalCount: 45);
        Assert.Equal("false", lastCtx.Response.Headers["X-Has-More"].ToString());
    }

    [Fact]
    public void ApplyCursorHeaders_EmitsCursorOnlyWhenHasMore()
    {
        var cursorId = Guid.NewGuid();
        var ctxMore = new DefaultHttpContext();
        PaginationHelper.ApplyCursorHeaders(ctxMore.Response, limit: 50, hasMore: true, nextCursor: cursorId);

        Assert.Equal("50", ctxMore.Response.Headers["X-Page-Size"].ToString());
        Assert.Equal("true", ctxMore.Response.Headers["X-Has-More"].ToString());
        Assert.Equal(cursorId.ToString(), ctxMore.Response.Headers["X-Next-Cursor"].ToString());

        var ctxEnd = new DefaultHttpContext();
        PaginationHelper.ApplyCursorHeaders(ctxEnd.Response, limit: 50, hasMore: false, nextCursor: null);

        Assert.Equal("false", ctxEnd.Response.Headers["X-Has-More"].ToString());
        Assert.False(ctxEnd.Response.Headers.ContainsKey("X-Next-Cursor"));
    }
}
