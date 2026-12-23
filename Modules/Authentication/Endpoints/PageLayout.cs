using System.Net;
using System.Text;
using TacticalRmmMcp.Modules.Common.Models;

namespace TacticalRmmMcp.Modules.Authentication.Endpoints;

internal static class PageLayout {
    internal static IResult Html(AppConfig config, string title, string body, int status = StatusCodes.Status200OK) =>
        Results.Content($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <meta name="referrer" content="no-referrer" />
              <title>{{WebUtility.HtmlEncode(title)}}</title>
              <link rel="stylesheet" href="{{WebUtility.HtmlEncode(PageAssets.Url(config, "tokens.css"))}}" />
              <link rel="stylesheet" href="{{WebUtility.HtmlEncode(PageAssets.Url(config, "signin.css"))}}" />
            </head>
            <body>
              <div class="frame">
                <p class="brand"><span aria-hidden="true">&gt;_</span> tactical rmm mcp</p>
                <main>{{body}}</main>
              </div>
            </body>
            </html>
            """, "text/html; charset=utf-8", Encoding.UTF8, status);
}
