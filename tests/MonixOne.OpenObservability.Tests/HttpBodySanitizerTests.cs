using System.Text.Json;
using Shouldly;
using Xunit;

namespace MonixOne.OpenObservability.Tests;

public sealed class HttpBodySanitizerTests
{
    [Theory]
    [InlineData("email", "eshulakovsky@example.ru", "esh***ru")]
    [InlineData("ACCESS_TOKEN", "abcdefghijklm", "abc***lm")]
    [InlineData("password", "abcdefghijkl", "[REDACTED]")]
    [InlineData("otp", "123456", "[REDACTED]")]
    [InlineData("email", "a@b.ru", "[REDACTED]")]
    [InlineData("secret", "", "[REDACTED]")]
    [InlineData("safe", "abcdefghijklm", "abcdefghijklm")]
    [InlineData("token", "😀😀😀😀😀😀😀", "[REDACTED]")]
    [InlineData("token", "😀😀😀😀😀😀😀😀😀😀😀😀😀", "😀😀😀***😀😀")]
    public void SensitiveStrings_PreserveOnlyABoundedPreview(
        string field,
        string value,
        string expected
    )
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { [field] = value });

        var masked = new HttpBodySanitizer().Sanitize(body, "application/json");

        using var document = JsonDocument.Parse(masked);
        document.RootElement.GetProperty(field).GetString().ShouldBe(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedFields_HaveTheSamePolicyInObjectsAndRootArrays(bool rootArray)
    {
        const string item =
            """{"users":[{"Email":"eshulakovsky@example.ru","otp":"123456","safe":"visible"}]}""";
        var masked = new HttpBodySanitizer().Sanitize(
            rootArray ? "[" + item + "]" : item,
            "application/problem+json"
        );

        using var document = JsonDocument.Parse(masked);
        var root = rootArray ? document.RootElement[0] : document.RootElement;
        var user = root.GetProperty("users")[0];
        user.GetProperty("Email").GetString().ShouldBe("esh***ru");
        user.GetProperty("otp").GetString().ShouldBe("[REDACTED]");
        user.GetProperty("safe").GetString().ShouldBe("visible");
        masked.ShouldNotContain("eshulakovsky");
    }

    [Fact]
    public void EncodedFormFields_MaskEveryRepeatedValueWithTheSamePolicy()
    {
        var masked = new HttpBodySanitizer().Sanitize(
            "em%61il=eshulakovsky%40example.ru&email=second%40example.ru&otp=123456&safe=visible&safe=another",
            "application/x-www-form-urlencoded; charset=utf-8"
        );

        using var document = JsonDocument.Parse(masked);
        document
            .RootElement.GetProperty("email")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ShouldBe(["esh***ru", "sec***ru"]);
        document.RootElement.GetProperty("otp")[0].GetString().ShouldBe("[REDACTED]");
        document
            .RootElement.GetProperty("safe")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ShouldBe(["visible", "another"]);
    }

    [Fact]
    public void IdentityPayload_PreservesMetadataAndMasksCredentialsAndPersonalData()
    {
        const string body = """
            {
              "client_id":"mobile-app",
              "token_type":"Bearer",
              "errorCode":"validation_failed",
              "error_description":"Invalid request: private-reflected-value",
              "failure_summary":"The request failed validation",
              "items":[{
                "requestId":"req-42",
                "challengeId":"challenge-42",
                "codeChallengeMethod":"S256",
                "emailConfirmed":true,
                "phoneNumberConfirmed":false,
                "messageId":"msg-42",
                "otpExpiresAt":"2026-12-15T07:00:00Z",
                "code":"123456",
                "OtpGrant":"private-otp-grant",
                "PasskeyGrant":"private-passkey-grant",
                "HTML":"<p>Your OTP is 123456</p>",
                "claims":[{"type":"email","value":"private@example.test","source":"identity"}]
              }]
            }
            """;

        var masked = new HttpBodySanitizer().Sanitize(body, "application/problem+json");

        using var document = JsonDocument.Parse(masked);
        var root = document.RootElement;
        root.GetProperty("client_id").GetString().ShouldBe("mobile-app");
        root.GetProperty("token_type").GetString().ShouldBe("Bearer");
        root.GetProperty("errorCode").GetString().ShouldBe("validation_failed");
        root.GetProperty("failure_summary").GetString().ShouldBe("The request failed validation");
        root.GetProperty("error_description").GetString().ShouldBe("[REDACTED]");
        var detail = root.GetProperty("items")[0];
        detail.GetProperty("requestId").GetString().ShouldBe("req-42");
        detail.GetProperty("challengeId").GetString().ShouldBe("challenge-42");
        detail.GetProperty("codeChallengeMethod").GetString().ShouldBe("S256");
        detail.GetProperty("emailConfirmed").GetBoolean().ShouldBeTrue();
        detail.GetProperty("phoneNumberConfirmed").GetBoolean().ShouldBeFalse();
        detail.GetProperty("messageId").GetString().ShouldBe("msg-42");
        detail.GetProperty("otpExpiresAt").GetString().ShouldBe("2026-12-15T07:00:00Z");
        detail.GetProperty("claims")[0].GetProperty("type").GetString().ShouldBe("email");
        detail.GetProperty("claims")[0].GetProperty("source").GetString().ShouldBe("identity");
        detail.GetProperty("claims")[0].GetProperty("value").GetString().ShouldBe("[REDACTED]");
        masked.ShouldNotContain("private");
        masked.ShouldNotContain("123456");
    }

    [Fact]
    public void MessageForm_HidesRecipientsAndOtpInBody()
    {
        var masked = new HttpBodySanitizer().Sanitize(
            "From=%2B15551234567&To=%2B15557654321&Body=Your+OTP+is+123456&messageId=msg-42",
            "application/x-www-form-urlencoded"
        );

        using var document = JsonDocument.Parse(masked);
        var root = document.RootElement;
        root.GetProperty("From")[0].GetString().ShouldBe("[REDACTED]");
        root.GetProperty("To")[0].GetString().ShouldBe("[REDACTED]");
        root.GetProperty("Body")[0].GetString().ShouldBe("[REDACTED]");
        root.GetProperty("messageId")[0].GetString().ShouldBe("msg-42");
    }

    [Theory]
    [InlineData("{\"email\":\"first@example.ru\",\"email\":\"second@example.ru\"}")]
    [InlineData("{\"token\":\"incomplete")]
    public void InvalidJson_NeverFallsBackToAPartiallyVisibleRawBody(string body)
    {
        new HttpBodySanitizer()
            .Sanitize(body, "application/json")
            .ShouldBe("[omitted: invalid_json]");
    }

    [Fact]
    public void ClaimsAndDottedKeys_MaskOnlyMatchingPaths()
    {
        const string body = """
            {
              "claims":{"value":"direct","role":{"nested":{"VALUE":"hidden"}}},
              "data":[{"Claims":[{"value":"hidden"}],"value":"visible"}],
              "profile.claims.0.value":"hidden",
              "user.access_token":"abcdefghijklm",
              "account.emailConfirmed":true,
              "other":{"value":"visible"},
              "to":"visible","state":"visible"
            }
            """;

        var masked = new HttpBodySanitizer().Sanitize(body, "application/json; charset=utf-8");

        using var document = JsonDocument.Parse(masked);
        var root = document.RootElement;
        root.GetProperty("claims").GetProperty("value").GetString().ShouldBe("direct");
        root.GetProperty("claims")
            .GetProperty("role")
            .GetProperty("nested")
            .GetProperty("VALUE")
            .GetString()
            .ShouldBe("[REDACTED]");
        root.GetProperty("data")[0]
            .GetProperty("Claims")[0]
            .GetProperty("value")
            .GetString()
            .ShouldBe("[REDACTED]");
        root.GetProperty("profile.claims.0.value").GetString().ShouldBe("[REDACTED]");
        root.GetProperty("user.access_token").GetString().ShouldBe("abc***lm");
        root.GetProperty("account.emailConfirmed").GetBoolean().ShouldBeTrue();
        root.GetProperty("data")[0].GetProperty("value").GetString().ShouldBe("visible");
        root.GetProperty("other").GetProperty("value").GetString().ShouldBe("visible");
        root.GetProperty("to").GetString().ShouldBe("visible");
        root.GetProperty("state").GetString().ShouldBe("visible");
    }

    [Fact]
    public void EscapedNamesAndNonStringValues_NeverExposeNestedSecrets()
    {
        const string body = """
            [{"\u0074oken":12345678901234,"secret":null,"otp":false,"password":true,
              "credentials":{"id":"hidden"},"cookies":["hidden"],"safe":[null,42,true]}]
            """;

        var masked = new HttpBodySanitizer().Sanitize(body, "application/json");

        masked.ShouldNotContain("hidden");
        using var document = JsonDocument.Parse(masked);
        var item = document.RootElement[0];
        item.GetProperty("token").GetString().ShouldBe("123***34");
        item.GetProperty("secret").GetString().ShouldBe("[REDACTED]");
        item.GetProperty("otp").GetString().ShouldBe("[REDACTED]");
        item.GetProperty("password").GetString().ShouldBe("[REDACTED]");
        item.GetProperty("credentials").GetString().ShouldBe("[REDACTED]");
        item.GetProperty("cookies").GetString().ShouldBe("[\n ***\n]");
        item.GetProperty("safe")[0].ValueKind.ShouldBe(JsonValueKind.Null);
        item.GetProperty("safe")[1].GetInt32().ShouldBe(42);
        item.GetProperty("safe")[2].GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void FormWithoutMessage_MasksStateButKeepsRoutingFields()
    {
        var masked = new HttpBodySanitizer().Sanitize(
            "STATE=hidden&state=hidden&from=origin&to=target&user.token=abcdefghijklm",
            "application/x-www-form-urlencoded"
        );

        using var document = JsonDocument.Parse(masked);
        var root = document.RootElement;
        root.GetProperty("STATE")
            .EnumerateArray()
            .Select(value => value.GetString())
            .ShouldBe(["[REDACTED]", "[REDACTED]"]);
        root.GetProperty("from")[0].GetString().ShouldBe("origin");
        root.GetProperty("to")[0].GetString().ShouldBe("target");
        root.GetProperty("user.token")[0].GetString().ShouldBe("abc***lm");
    }

    [Fact]
    public void Limits_ApplyToUtf8InputAndEscapedOutputSeparately()
    {
        var sanitizer = new HttpBodySanitizer();
        const int limit = HttpLoggingConfiguration.BodyLimitBytes;
        sanitizer
            .Sanitize(new string('я', limit / 2), "application/json")
            .ShouldBe("[omitted: body_limit]");
        var expanded = "{\"name\":\"" + new string('я', 3000) + "\"}";
        sanitizer.Sanitize(expanded, "application/json").ShouldBe("[omitted: masked_body_limit]");
        sanitizer
            .Sanitize("name=" + new string('я', 3000), "application/x-www-form-urlencoded")
            .ShouldBe("[omitted: masked_body_limit]");

        const string empty = "{\"safe\":\"\"}";
        var padding = limit - sanitizer.Sanitize(empty, "application/json").Length;
        var exact = empty.Insert(empty.Length - 2, new string('x', padding));
        sanitizer.Sanitize(exact, "application/json").Length.ShouldBe(limit);
        sanitizer
            .Sanitize(exact.Insert(exact.Length - 2, "x"), "application/json")
            .ShouldBe("[omitted: masked_body_limit]");
    }

    [Fact]
    public void InvalidNestedData_IsRejectedEvenWhenMaskedOrBeyondOutputLimit()
    {
        var sanitizer = new HttpBodySanitizer();
        var body = """{"credentials":{"name":"first","\u006eame":"second"}}""";
        sanitizer.Sanitize(body, "application/json").ShouldBe("[omitted: invalid_json]");
        var truncated = "{\"name\":\"" + new string('я', 3000) + "\"";
        sanitizer.Sanitize(truncated, "application/json").ShouldBe("[omitted: invalid_json]");
        sanitizer
            .Sanitize(new string('[', 33) + new string(']', 33), "application/json")
            .ShouldBe("[omitted: invalid_json]");
    }

    [Fact]
    public void NestedPayload_AllocationsRemainBoundedAfterWarmup()
    {
        var body = JsonSerializer.Serialize(
            new
            {
                items = Enumerable
                    .Range(0, 100)
                    .Select(id => new
                    {
                        id,
                        name = "location",
                        category = "park",
                        email = "hidden@example.test",
                    }),
            }
        );
        var sanitizer = new HttpBodySanitizer();
        sanitizer.Sanitize(body, "application/json");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var masked = sanitizer.Sanitize(body, "application/json");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        using var document = JsonDocument.Parse(masked);
        document
            .RootElement.GetProperty("items")[99]
            .GetProperty("email")
            .GetString()
            .ShouldBe("hid***st");
        // Запас для различий между средами CI. Регрессия к перебору regex даёт сотни МБ.
        allocated.ShouldBeLessThan(512 * 1024L);
    }
}
