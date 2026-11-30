using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Interfaces;
using Kinetic3D.Application.Common.Payments;

namespace Kinetic3D.Infrastructure.Services;

/// <summary>
/// Typed HttpClient for Kalo Pay API v1. BaseAddress, Bearer key and timeout are set in DependencyInjection.
/// Paths are relative (no leading slash) so a BaseUrl with a path prefix keeps working.
/// </summary>
public class KaloPayClient : IKaloPayClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public KaloPayClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public Task<KaloPayPayment> CreatePaymentAsync(KaloPayCreatePaymentRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, "v1/payments", request, idempotencyKey, cancellationToken);

    public Task<KaloPayPayment> GetPaymentAsync(string paymentId, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, $"v1/payments/{Uri.EscapeDataString(paymentId)}", null, null, cancellationToken);

    public Task<KaloPayPayment> CancelPaymentAsync(string paymentId, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, $"v1/payments/{Uri.EscapeDataString(paymentId)}/cancel", null, null, cancellationToken);

    private async Task<KaloPayPayment> SendAsync(HttpMethod method, string path, object? body, string? idempotencyKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), JsonOptions), Encoding.UTF8, "application/json");
        }
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new KaloPayException(0, "network_error", ex.Message, inner: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new KaloPayException(0, "timeout", "request timed out", inner: ex);
        }

        using (response)
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw KaloPayException.FromResponse((int)response.StatusCode, json);
            }

            KaloPayPayment? payment;
            try
            {
                payment = JsonSerializer.Deserialize<KaloPayPayment>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new KaloPayException((int)response.StatusCode, "invalid_response", "response is not a payment object", inner: ex);
            }

            if (payment == null || string.IsNullOrWhiteSpace(payment.Id))
            {
                throw new KaloPayException((int)response.StatusCode, "invalid_response", "response has no payment id");
            }
            return payment;
        }
    }
}
