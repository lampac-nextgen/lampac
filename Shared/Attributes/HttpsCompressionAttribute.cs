using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Shared.Attributes;

[AttributeUsage(AttributeTargets.Method)]
public class HttpsCompressionAttribute : ResultFilterAttribute
{
    protected virtual bool Enabled => true;

    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is EmptyResult or ContentResult or FileResult) Enable(context.HttpContext);
    }

    public void Enable(HttpContext context)
    {
        if (!context.Request.IsHttps || context.Response.StatusCode != StatusCodes.Status200OK || !Enabled) return;
        context.Features.Get<IHttpsCompressionFeature>()?.Mode = HttpsCompressionMode.Compress;
    }
}
