using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Aiursoft.DocsViewer.Authorization;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireLoginToReadAttribute : TypeFilterAttribute
{
    public RequireLoginToReadAttribute() : base(typeof(RequireLoginToReadFilter))
    {
    }

    private sealed class RequireLoginToReadFilter(GlobalSettingsService globalSettingsService) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (context.HttpContext.User.Identity?.IsAuthenticated != true &&
                await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead))
            {
                context.Result = new ChallengeResult();
                return;
            }

            await next();
        }
    }
}
