using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services;

/// <summary>
/// Reads every page of a lookup by name, so that "one match" is decided from all the rows: one page with
/// <c>MoreRecords</c> set is not proof that no other record matches (#1937).
/// </summary>
internal static class NameLookupPaging
{
    /// <summary>Rows asked for per page.</summary>
    internal const int PageSize = 250;

    /// <summary>
    /// Reads every page of <paramref name="query"/>. A page that says more records follow but returns no rows, or
    /// the same paging cookie as the page before, makes no progress; the lookup is then refused rather than read
    /// forever or decided from part of the rows.
    /// </summary>
    internal static async Task<List<Entity>> RetrieveAllAsync(
        IPooledClient client,
        QueryExpression query,
        CancellationToken cancellationToken)
    {
        var rows = new List<Entity>();
        string? pagingCookie = null;
        var pageNumber = 1;

        while (true)
        {
            query.PageInfo = new PagingInfo
            {
                PageNumber = pageNumber,
                Count = PageSize,
                PagingCookie = pagingCookie
            };

            var page = await client.RetrieveMultipleAsync(query, cancellationToken);
            rows.AddRange(page.Entities);

            if (!page.MoreRecords)
            {
                return rows;
            }

            // Without a cookie the next page is asked for by number, which Dataverse also serves.
            if (page.Entities.Count == 0 || (page.PagingCookie is not null && page.PagingCookie == pagingCookie))
            {
                throw new PpdsException(
                    ErrorCodes.Operation.Dependency,
                    $"Dataverse said more '{query.EntityName}' records match but returned no further page, so it " +
                    "cannot be told whether the name matches exactly one record. Nothing was changed.");
            }

            pagingCookie = page.PagingCookie;
            pageNumber++;
        }
    }
}
