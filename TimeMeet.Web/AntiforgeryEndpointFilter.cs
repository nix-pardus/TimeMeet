using Microsoft.AspNetCore.Antiforgery;

namespace TimeMeet.Web;

public sealed class AntiforgeryEndpointFilter(IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var validationFeature = context.HttpContext.Features.Get<IAntiforgeryValidationFeature>();
        var isValid = validationFeature is not null
            ? validationFeature.IsValid
            : await antiforgery.IsRequestValidAsync(context.HttpContext);

        return isValid ? await next(context) : Results.BadRequest();
    }
}
