using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Features.Settings;
using PosApi.Tenancy;

namespace PosApi.Features.Catalog;

public sealed record AiSettingsBody(string? ApiKey, string? Model, bool? Clear);

/// <summary>
/// The Anthropic key and model for AI menu import, set once in Ayn → Settings → AI and kept encrypted in the control
/// database. Reading, limits, budgets and saving live in Features/MenuAi.
/// </summary>
public static class MenuImport
{
    public const string KeySetting = "ai.anthropic_key_enc", ModelSetting = "ai.model", DefaultModel = "claude-sonnet-5-5";
    private const string Purpose = "ai";

    public static void MapMenuImport(this IEndpointRouteBuilder app)
    {
        var sa = app.MapGroup("/api/sa/settings/ai").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        sa.MapGet("", async (ControlStore control, CancellationToken ct) => Results.Ok(await StateAsync(control, ct)));
        sa.MapPut("", async (AiSettingsBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (b.Clear == true) await PlatformSettings.SetAsync(control, KeySetting, null, u.Username, ct);
            else if (!string.IsNullOrWhiteSpace(b.ApiKey))
            {
                var key = b.ApiKey.Trim();
                if (!key.StartsWith("sk-ant-", StringComparison.Ordinal) || key.Length < 30)
                    return Results.Json(new { code = "validation_failed", field = "apiKey", message = "That does not look like an Anthropic API key (it starts with sk-ant-).", messageEn = "That does not look like an Anthropic API key (it starts with sk-ant-)." }, statusCode: 422);
                await PlatformSettings.SetAsync(control, KeySetting, SecretBox.Protect(key, control.Configuration, Purpose), u.Username, ct);
            }
            if (b.Model is { } m)
            {
                m = m.Trim();
                if (m.Length is 0 or > 80 || !m.StartsWith("claude-", StringComparison.Ordinal))
                    return Results.Json(new { code = "validation_failed", field = "model", message = "Model names start with claude-.", messageEn = "Model names start with claude-." }, statusCode: 422);
                await PlatformSettings.SetAsync(control, ModelSetting, m, u.Username, ct);
            }
            return Results.Ok(await StateAsync(control, ct));
        });

        var g = app.MapGroup("/api/catalog/import").WithTags("Catalog").RequireAuthorization().RequireRateLimiting("standard");
        /* Older POSMAIN builds ask this; the new screen uses /api/catalog/import/config. */
        g.MapGet("/capabilities", () => Results.Ok(new { photos = false, maxImages = 0 }))
            .RequireAuthorization(PermissionPolicy.For("products.create"));
    }

    private static async Task<object> StateAsync(ControlStore control, CancellationToken ct)
    {
        var key = await KeyAsync(control, ct);
        return new { keySet = key is not null, keyEnd = key is null ? null : key[^4..], model = await PlatformSettings.GetAsync(control, ModelSetting, ct) ?? DefaultModel, defaultModel = DefaultModel };
    }

    public static async Task<string?> KeyAsync(ControlStore control, CancellationToken ct)
    {
        var enc = await PlatformSettings.GetAsync(control, KeySetting, ct);
        if (string.IsNullOrEmpty(enc)) return null;
        try { return SecretBox.Unprotect(enc, control.Configuration, Purpose); } catch (Exception) { return null; }
    }

}
