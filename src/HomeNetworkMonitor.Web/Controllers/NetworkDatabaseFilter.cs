using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.SqlClient;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>
/// The schema is plain SQL scripts that are run by hand on SQL Server (SQLite sets itself up). A
/// page that needs a table which is not there yet says which scripts to run, instead of the generic
/// error page: SQL Server error 208 ("Invalid object name") or SQLite's "no such table".
/// </summary>
public sealed class NetworkDatabaseFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var error = context.Exception as System.Data.Common.DbException ?? context.Exception.InnerException as System.Data.Common.DbException;
        var table = error switch
        {
            SqlException { Number: 208 } sql => System.Text.RegularExpressions.Regex.Match(sql.Message, @"'(?:dbo\.)?(\w+)'").Groups[1].Value,
            Microsoft.Data.Sqlite.SqliteException lite when lite.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase)
                => System.Text.RegularExpressions.Regex.Match(lite.Message, @"no such table: (?:main\.)?(\w+)").Groups[1].Value,
            _ => null,
        };
        if (string.IsNullOrEmpty(table)) return;
        // 503: the page reads it as a page, and the scripts' endpoints read it as "not available"
        // (the Link tab, for one, hides itself rather than parsing HTML as data).
        context.Result = new ViewResult
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable,
            ViewName = "~/Views/Shared/DatabasePending.cshtml",
            ViewData = new ViewDataDictionary(new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), context.ModelState)
            {
                ["Table"] = table,
            },
        };
        context.ExceptionHandled = true;
    }
}
