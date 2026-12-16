namespace ProjectBeacon.Web.Tests;

using System.Globalization;
using System.Net;
using TestContext = global::Bunit.BunitContext; // bUnit 2 renamed TestContext to BunitContext; the alias keeps existing signatures.
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Web.Shared;

public sealed class UiNotificationServiceTests
{
    [Fact]
    public async Task ReportException_ReturnsDiagnosticIdForSafeUserMessage()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var diagnosticId = notifications.ReportException(
                new InvalidOperationException("NpgsqlException: private-db.internal:5432"),
                "AnErrorOccurred",
                "load Control Plane data");

            Assert.Matches("^[a-f0-9]{8}$", diagnosticId);
            var message = notifications.FormatDiagnosticMessage("AnErrorOccurred", diagnosticId);
            Assert.Contains(diagnosticId, message, StringComparison.Ordinal);
            Assert.DoesNotContain("NpgsqlException", message, StringComparison.Ordinal);
            Assert.DoesNotContain("private-db.internal", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_IncludesOperationContextAndReturnedDetail()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var failure = Result.Failure(
                "Проект недоступен.",
                ErrorCodes.ValidationFailed,
                ErrorKind.Validation);
            var message = notifications.FormatFailure(
                failure,
                "Настройки проекта",
                "Загрузить");

            Assert.Contains("Настройки проекта", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Загрузить", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Проект недоступен.", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_InternalError_DoesNotExposeTechnicalDetails()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(
                "NpgsqlException: connection refused at db.internal:5432",
                "сохранение настроек",
                ErrorCodes.InternalError);

            Assert.Contains("сохранение настроек", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Диагностический ID:", message, StringComparison.Ordinal);
            Assert.DoesNotContain("NpgsqlException", message, StringComparison.Ordinal);
            Assert.DoesNotContain("db.internal", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Theory]
    [InlineData(ErrorCodes.Unauthorized, "войдите")]
    [InlineData(ErrorCodes.Forbidden, "Недостаточно прав")]
    [InlineData(ErrorCodes.NotFound, "не найден")]
    [InlineData(ErrorCodes.Conflict, "конфликт")]
    public async Task FormatFailure_MapsBusinessErrorCodesToSpecificMessages(string errorCode, string expectedText)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(
                "A backend detail that is not needed for this error category.",
                "сохранение шаблона",
                errorCode,
                "Сохранить");

            Assert.Contains("сохранение шаблона", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Сохранить", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(expectedText, message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_Unavailable_ExplainsTemporaryOutageAndIncludesDiagnosticId()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(
                "Gateway timeout at internal-service:8080",
                "загрузка рабочих станций",
                ErrorCodes.Unavailable,
                "Загрузить");

            Assert.Contains("временно недоступен", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Загрузить", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Диагностический ID:", message, StringComparison.Ordinal);
            Assert.DoesNotContain("internal-service", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "validation detail", "validation detail")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "field is required", "field is required")]
    public async Task FormatHttpFailure_ValidationStatus_PreservesSafeValidationDetail(HttpStatusCode statusCode, string detail, string expected)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatHttpFailure(statusCode, detail, "регистрация", "Отправить");

            Assert.Contains("регистрация", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Отправить", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(expected, message, StringComparison.Ordinal);
            Assert.DoesNotContain("Диагностический ID:", message, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "войдите в систему")]
    [InlineData(HttpStatusCode.Forbidden, "Недостаточно прав")]
    [InlineData(HttpStatusCode.NotFound, "не найден")]
    [InlineData(HttpStatusCode.Conflict, "конфликтуют")]
    public async Task FormatHttpFailure_MapsKnownStatusCodes(HttpStatusCode statusCode, string expected)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatHttpFailure(statusCode, "internal response detail", "настройки", "Сохранить");

            Assert.Contains("настройки", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Сохранить", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(expected, message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("internal response detail", message, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "временно недоступен")]
    [InlineData(HttpStatusCode.InternalServerError, "внутренней ошибки")]
    public async Task FormatHttpFailure_ServerStatus_HidesResponseDetailsAndAddsDiagnosticId(HttpStatusCode statusCode, string expected)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatHttpFailure(statusCode, "private-db.internal:5432 connection failed", "регистрация", "Отправить");

            Assert.Contains(expected, message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Диагностический ID:", message, StringComparison.Ordinal);
            Assert.DoesNotContain("private-db.internal", message, StringComparison.OrdinalIgnoreCase);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }
    }
    [Fact]
    public async Task FormatUnknownReasonCode_UsesLocalizedFallbackAndDoesNotExposeMachineCode()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();
            var message = notifications.FormatUnknownReasonCode(
                "FutureLandingFailureCode", "LandingReasonUnknown", "display Git landing reason");
            Assert.Contains("не распознаёт", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Диагностический ID:", message, StringComparison.Ordinal);
            Assert.DoesNotContain("FutureLandingFailureCode", message, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }
    }


    [Fact]
    public async Task FormatFailure_ResultOverload_UsesMachineReadableErrorCode()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();
            var result = Result.Failure<string>("internal detail should be ignored", ErrorCodes.Conflict, ErrorKind.Conflict);

            var message = notifications.FormatFailure(result, "настройки проекта", "Сохранить");

            Assert.Contains("конфликт", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("настройки проекта", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Сохранить", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("internal detail", message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_InviteEmailMismatch_ShowsSafeSpecificExplanation()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(
                "Email does not match invite.",
                "приглашения",
                ErrorCodes.InviteEmailMismatch,
                "Принять");

            Assert.Contains("другой адрес электронной почты", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Принять", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Email does not match invite.", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_InviteInvalidOrExpired_UsesLocalizedRecoveryInstruction()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(
                "Invite is no longer valid.",
                "приглашения",
                ErrorCodes.InviteInvalidOrExpired,
                "Принять");

            Assert.Contains("недействительно", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("попросите отправителя прислать новое приглашение", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Invite is no longer valid.", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_UnknownMachineCode_DoesNotExposeBackendDetail()
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(
                "SQLSTATE 08006 at private-db.internal",
                "загрузка приглашения",
                "future_error_code",
                "Загрузить");

            Assert.Contains("Диагностический ID:", message, StringComparison.Ordinal);
            Assert.DoesNotContain("SQLSTATE", message, StringComparison.Ordinal);
            Assert.DoesNotContain("private-db.internal", message, StringComparison.Ordinal);
            Assert.DoesNotContain("future_error_code", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Theory]
    [InlineData("Error")]
    [InlineData("")]
    public async Task FormatFailure_GenericDetailWithoutErrorCode_ProducesDiagnosticId(string? detail)
    {
        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
            await using var context = CreateContext();
            var notifications = context.Services.GetRequiredService<IUiNotificationService>();

            var message = notifications.FormatFailure(detail, "сохранение шаблона");

            Assert.Contains("сохранение шаблона", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Диагностический ID:", message, StringComparison.Ordinal);
            Assert.DoesNotContain("AnErrorOccurred", message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [Fact]
    public async Task FormatFailure_SuccessfulResult_ReturnsNoErrorMessage()
    {
        await using var context = CreateContext();
        var notifications = context.Services.GetRequiredService<IUiNotificationService>();
        var result = Result.Ok<string>("saved");

        Assert.Equal(string.Empty, notifications.FormatFailure(result, "настройки проекта", "Сохранить"));
    }

    private static TestContext CreateContext()
    {
        var context = new TestContext();
        context.Services.AddLogging();
        context.Services.AddLocalization();
        context.Services.AddMudServices();
        context.Services.AddUiNotifications();
        return context;
    }
}
