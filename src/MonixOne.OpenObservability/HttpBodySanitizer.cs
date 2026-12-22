using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Nerdbank.Streams;

namespace MonixOne.OpenObservability;

/// <summary>
/// Redacts sensitive HTTP JSON and form fields.
/// Malformed or incomplete data never falls back to raw text.
/// </summary>
internal sealed class HttpBodySanitizer
{
    private static readonly HashSet<string> _partialMasks = new(StringComparer.OrdinalIgnoreCase)
    {
        "email",
        "emailAddress",
        "email_address",
        "phone",
        "phoneNumber",
        "phone_number",
        "contact",
        "contactValue",
        "contact_value",
        "recipient",
        "destination",
        "number",
        "username",
        "user_name",
        "firstName",
        "first_name",
        "lastName",
        "last_name",
        "fullName",
        "full_name",
        "birthDate",
        "birth_date",
        "dateOfBirth",
        "date_of_birth",
        "cardNumber",
        "card_number",
        "ssn",
        "iban",
        "password",
        "passwd",
        "pwd",
        "oldPassword",
        "old_password",
        "newPassword",
        "new_password",
        "currentPassword",
        "current_password",
        "secret",
        "clientSecret",
        "client_secret",
        "client-secret",
        "token",
        "accessToken",
        "access_token",
        "refreshToken",
        "refresh_token",
        "idToken",
        "id_token",
        "id_token_hint",
        "token_hint",
        "sessionToken",
        "session_token",
        "bearerToken",
        "bearer_token",
        "authorization",
        "cookie",
        "cookies",
        "set-cookie",
        "apiKey",
        "api_key",
        "api-key",
    };

    private static readonly HashSet<string> _fullMasks = new(StringComparer.OrdinalIgnoreCase)
    {
        "code",
        "otp",
        "otpCode",
        "otp_code",
        "otpGrant",
        "otp_grant",
        "passkeyGrant",
        "passkey_grant",
        "authorizationCode",
        "authorization_code",
        "codeVerifier",
        "code_verifier",
        "verificationCode",
        "verification_code",
        "confirmationCode",
        "confirmation_code",
        "challenge",
        "codeChallenge",
        "code_challenge",
        "nonce",
        "credential",
        "credentials",
        "assertion",
        "signature",
        "clientDataJSON",
        "attestationObject",
        "authenticatorData",
        "userHandle",
        "allowCredentials",
        "excludeCredentials",
        "privateKey",
        "private_key",
        "signingKey",
        "signing_key",
        "hmacKey",
        "hmac_key",
        "cvv",
        "text",
        "body",
        "html",
        // Arbitrary error descriptions may contain reflected secrets.
        "message",
        "detail",
        "errorDescription",
        "error_description",
        "errorMessage",
        "error_message",
        "exception",
        "stackTrace",
        "stack_trace",
    };

    private static readonly JsonSerializerOptions _indented = new() { WriteIndented = true };

    internal string Sanitize(string body, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;
        var size = Encoding.UTF8.GetByteCount(body);
        if (size >= HttpLoggingConfiguration.BodyLimitBytes)
            return "[omitted: body_limit]";

        try
        {
            var mediaType = contentType?.Split(';', 2)[0].Trim();
            if (
                string.Equals(
                    mediaType,
                    "application/x-www-form-urlencoded",
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return SanitizeForm(body);
            if (
                string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true
            )
                return SanitizeJson(body, size);

            return "[omitted: unsupported_content_type]";
        }
        catch (JsonException)
        {
            return "[omitted: invalid_json]";
        }
        catch (InvalidOperationException)
        {
            return "[omitted: invalid_json]";
        }
        catch (ArgumentException)
        {
            return "[omitted: invalid_json]";
        }
    }

    private static string SanitizeForm(string body)
    {
        var form = QueryHelpers.ParseQuery(body);
        var message = form.ContainsKey("Body");
        var result = new Dictionary<string, string?[]>(form.Count);
        foreach (var (key, values) in form)
        {
            var name = key.AsSpan().TrimEnd('\n');
            var recipient =
                message
                && (
                    name.Equals("from", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("to", StringComparison.OrdinalIgnoreCase)
                );
            var mask =
                recipient || name.Equals("state", StringComparison.OrdinalIgnoreCase)
                    ? Mask.Full
                    : GetMask(name, 0, out _);
            var items = values.ToArray();
            for (var i = 0; i < items.Length; i++)
            {
                if (mask == Mask.Full)
                    items[i] = "[REDACTED]";
                else if (mask == Mask.Partial)
                    items[i] = MaskValue(items[i] ?? string.Empty);
            }
            result.Add(key, items);
        }

        var masked = JsonSerializer.SerializeToUtf8Bytes(result);
        return masked.Length > HttpLoggingConfiguration.BodyLimitBytes
            ? "[omitted: masked_body_limit]"
            : Encoding.UTF8.GetString(masked);
    }

    private static string SanitizeJson(string body, int size)
    {
        // Проверяем всё тело до записи, включая дубликаты внутри скрываемых объектов.
        using var document = JsonDocument.Parse(
            body,
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false }
        );
        var root = document.RootElement;
        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return "[omitted: unsupported_json_root]";

        using var buffer = new Sequence<byte>(ArrayPool<byte>.Shared) { MinimumSpanLength = size };
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true });
        // Сохраняем отступы корневого массива и прежний расчёт лимита без обёртки.
        if (root.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("items");
        }
        var offset = writer.BytesPending;
        if (!WriteMasked(writer, root, 0, HttpLoggingConfiguration.BodyLimitBytes + offset))
            return "[omitted: masked_body_limit]";
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.AsReadOnlySequence.Slice(offset));
    }

    private static bool WriteMasked(
        Utf8JsonWriter writer,
        JsonElement element,
        int claimsDepth,
        int limit
    )
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name;
                    var mask = GetMask(name, claimsDepth, out var depth);
                    writer.WritePropertyName(name);
                    if (mask == Mask.Full)
                        writer.WriteStringValue("[REDACTED]");
                    else if (mask == Mask.Partial)
                    {
                        var value = property.Value;
                        var text = value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                            ? JsonSerializer.Serialize(value, _indented)
                            : value.ToString();
                        writer.WriteStringValue(MaskValue(text));
                    }
                    else if (!WriteMasked(writer, property.Value, depth, limit))
                        return false;
                    if (writer.BytesCommitted + writer.BytesPending > limit)
                        return false;
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    if (!WriteMasked(writer, item, claimsDepth == 0 ? 0 : claimsDepth + 1, limit))
                        return false;
                }
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
        return writer.BytesCommitted + writer.BytesPending <= limit;
    }

    private enum Mask
    {
        None,
        Partial,
        Full,
    }

    private static Mask GetMask(ReadOnlySpan<char> name, int depth, out int childDepth)
    {
        // claims.*.value требует хотя бы один промежуточный сегмент, включая индекс массива.
        // Старые правила также распознают пути с точками внутри одного имени.
        int dot;
        while ((dot = name.IndexOf('.')) >= 0)
        {
            depth = NextDepth(name[..dot], depth);
            name = name[(dot + 1)..];
        }
        name = name.TrimEnd('\n');
        childDepth = NextDepth(name, depth);
        if (
            depth >= 2 && name.Equals("value", StringComparison.OrdinalIgnoreCase)
            || _fullMasks.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)
        )
            return Mask.Full;
        return _partialMasks.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)
            ? Mask.Partial
            : Mask.None;
    }

    private static int NextDepth(ReadOnlySpan<char> name, int depth) =>
        depth > 0 ? depth + 1
        : name.Equals("claims", StringComparison.OrdinalIgnoreCase) ? 1
        : 0;

    private static string MaskValue(string value)
    {
        var characters = StringInfo.ParseCombiningCharacters(value);
        return characters.Length > 12
            ? value[..characters[3]] + "***" + value[characters[^2]..]
            : "[REDACTED]";
    }
}
