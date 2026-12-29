using System.Globalization;

namespace QimErp.Proxy.Mobile.WebApi.Services;

public static class MobileResponseHeaders
{
    public static void ApplyNoStore(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store, no-cache, max-age=0, must-revalidate, private";
        response.Headers.Pragma = "no-cache";
        response.Headers.Expires = "0";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    public static IResult ToMobileIResult<T>(this Result<T> result)
    {
        if (!result.IsFailure)
        {
            return Results.Ok(result.ToResponse());
        }

        var statusCode = int.TryParse(result.Code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 400 and <= 599
            ? parsed
            : StatusCodes.Status400BadRequest;

        var payload = new
        {
            isSuccess = false,
            isFailure = true,
            error = result.Error,
            message = result.Message,
            code = result.Code
        };

        return Results.Json(payload, statusCode: statusCode);
    }
}
