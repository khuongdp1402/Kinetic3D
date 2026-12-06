using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kinetic3D.Application.Common.Interfaces;
using Kinetic3D.Application.Common.Payments;
using Kinetic3D.Domain.Entities;
using Kinetic3D.Domain.Enums;
using Kinetic3D.Infrastructure.Settings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kinetic3D.WebAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CreditsController : ControllerBase
{
    private readonly IApplicationDbContext _context;
    private readonly ICurrentUserService _currentUserService;
    private readonly IKaloPayPaymentService _kaloPayPaymentService;
    private readonly PaymentSettings _paymentSettings;
    private readonly ILogger<CreditsController> _logger;
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;

    public CreditsController(
        IApplicationDbContext context,
        ICurrentUserService currentUserService,
        IKaloPayPaymentService kaloPayPaymentService,
        IOptions<PaymentSettings> paymentSettings,
        ILogger<CreditsController> logger,
        IWebHostEnvironment environment,
        IConfiguration configuration)
    {
        _context = context;
        _currentUserService = currentUserService;
        _kaloPayPaymentService = kaloPayPaymentService;
        _paymentSettings = paymentSettings.Value;
        _logger = logger;
        _environment = environment;
        _configuration = configuration;
    }

    public record CreditPackageDto(
        string Id,
        string Name,
        int Credits,
        int BonusCredits,
        decimal PriceVnd,
        decimal PriceUsd,
        string Badge,
        string Description,
        bool IsPopular
    );

    [HttpGet("packages")]
    public IActionResult GetPackages()
    {
        var packages = new List<CreditPackageDto>
        {
            new CreditPackageDto(
                Id: "pkg-100",
                Name: "Starter Pack",
                Credits: 100,
                BonusCredits: 0,
                PriceVnd: 49000,
                PriceUsd: 1.99m,
                Badge: "Trải Nghiệm",
                Description: "Phù hợp tạo thử 1-2 mô hình 3D nháp hoặc kiểm tra độ phân giải lưới.",
                IsPopular: false
            ),
            new CreditPackageDto(
                Id: "pkg-500",
                Name: "Creator Pack",
                Credits: 500,
                BonusCredits: 50,
                PriceVnd: 199000,
                PriceUsd: 7.99m,
                Badge: "Tặng +50",
                Description: "Dành cho nhà sáng tạo cá nhân: Text-to-3D độ chi tiết cao, xuất file GLB/OBJ.",
                IsPopular: false
            ),
            new CreditPackageDto(
                Id: "pkg-2000",
                Name: "Pro Workshop",
                Credits: 2000,
                BonusCredits: 300,
                PriceVnd: 599000,
                PriceUsd: 23.99m,
                Badge: "Phổ Biến Nhất",
                Description: "Tối ưu cho xưởng & nhà thiết kế: Ưu tiên render cao nhất, remesh quad lưới mượt.",
                IsPopular: true
            ),
            new CreditPackageDto(
                Id: "pkg-5000",
                Name: "Studio Lab",
                Credits: 5000,
                BonusCredits: 1000,
                PriceVnd: 1290000,
                PriceUsd: 49.99m,
                Badge: "Tiết Kiệm 35%",
                Description: "Dành cho đội ngũ chuyên nghiệp: Không giới hạn concurrent tasks, hỗ trợ kỹ thuật 1-1.",
                IsPopular: false
            )
        };

        return Ok(packages);
    }

    public class CreateCreditOrderRequest
    {
        public string PackageId { get; set; } = string.Empty;
        public string Currency { get; set; } = "VND"; // "VND" or "USD"
        public string? Email { get; set; }
        public Guid? UserId { get; set; }
    }

    [HttpPost("order")]
    [Authorize]
    public async Task<IActionResult> CreateCreditOrder([FromBody] CreateCreditOrderRequest request, CancellationToken cancellationToken)
    {
        var currentUserId = _currentUserService.UserId ?? request.UserId;
        if (currentUserId == null)
        {
            return Unauthorized(new { message = "Vui lòng đăng nhập để nạp credit." });
        }

        var packages = (GetPackages() as OkObjectResult)?.Value as List<CreditPackageDto>;
        var pkg = packages?.FirstOrDefault(p => p.Id == request.PackageId) ?? packages?.FirstOrDefault();
        if (pkg == null)
        {
            return BadRequest(new { message = "Không tìm thấy gói credit hợp lệ." });
        }

        var topupCode = $"KINETIC_CREDITS_{DateTime.UtcNow:MMddHHmm}_{Guid.NewGuid().ToString("N")[..4].ToUpper()}";

        if (_paymentSettings.IsKaloPay)
        {
            return await CreateKaloPayTopupAsync(pkg, topupCode, cancellationToken);
        }

        decimal amount = request.Currency.ToUpper() == "USD" ? pkg.PriceUsd : pkg.PriceVnd;

        // Casso VietQR Details for Timo (Ban Viet Bank)
        var bankId = "TIMO";
        var accountNo = "9021597313131";
        var accountName = "DO PHU KHUONG";
        var qrUrl = $"https://img.vietqr.io/image/{bankId}-{accountNo}-compact2.png?amount={(long)pkg.PriceVnd}&addInfo={topupCode}&accountName={Uri.EscapeDataString(accountName)}";

        return Ok(new
        {
            TopupCode = topupCode,
            Package = pkg,
            Amount = amount,
            Currency = request.Currency.ToUpper(),
            TotalCredits = pkg.Credits + pkg.BonusCredits,
            VietQr = new
            {
                BankId = bankId,
                AccountNo = accountNo,
                AccountName = accountName,
                QrUrl = qrUrl,
                Description = topupCode
            }
        });
    }

    // Kalo Pay charges VND only. The top-up belongs to the signed-in user (never to a user id from the body);
    // credits are added by the webhook or the status refresh below, not by the client.
    private async Task<IActionResult> CreateKaloPayTopupAsync(CreditPackageDto pkg, string topupCode, CancellationToken cancellationToken)
    {
        if (_currentUserService.UserId is not Guid userId)
        {
            return Unauthorized(new { message = "Vui lòng đăng nhập để nạp credit." });
        }

        var topup = new CreditTopup
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            PackageId = pkg.Id,
            Credits = pkg.Credits + pkg.BonusCredits,
            AmountVnd = pkg.PriceVnd,
            TopupCode = topupCode,
            Status = CreditTopupStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };

        KaloPayCheckoutDto payment;
        try
        {
            payment = await _kaloPayPaymentService.CreateTopupPaymentAsync(topup, $"Kinetic3D - {pkg.Name}", cancellationToken);
        }
        catch (KaloPayException ex)
        {
            _logger.LogError("[KaloPay] Không tạo được payment nạp credit {TopupCode}: {Error}", topupCode, ex.Message);
            return StatusCode(502, new { message = "Chưa tạo được mã thanh toán, vui lòng thử lại sau ít phút." });
        }

        // Same shape as the Casso response (vietQr.*) so the modal renders it unchanged; Description = transfer content.
        return Ok(new
        {
            TopupCode = topupCode,
            Package = pkg,
            Amount = pkg.PriceVnd,
            Currency = "VND",
            TotalCredits = topup.Credits,
            PaymentProvider = PaymentProviders.KaloPay,
            KaloPay = payment,
            VietQr = new
            {
                BankId = payment.Bank.Code,
                AccountNo = payment.Bank.AccountNumber,
                AccountName = payment.Bank.AccountName,
                QrUrl = payment.QrImageUrl,
                Description = payment.TransferContent
            }
        });
    }

    [HttpGet("topups/{topupCode}")]
    [Authorize]
    public async Task<IActionResult> GetTopupStatus(string topupCode, CancellationToken cancellationToken, [FromQuery] bool refresh = false)
    {
        if (_currentUserService.UserId is not Guid userId)
        {
            return Unauthorized(new { message = "Vui lòng đăng nhập." });
        }

        var topup = await FindTopupAsync(topupCode, userId, cancellationToken);
        if (topup == null)
        {
            return NotFound(new { message = "Không tìm thấy giao dịch nạp credit." });
        }

        // "Xác nhận đã chuyển khoản" with a late webhook: ask Kalo Pay directly (throttled per payment).
        if (refresh && topup.Status != CreditTopupStatus.Paid && !string.IsNullOrEmpty(topup.KaloPayPaymentId))
        {
            try
            {
                if (await _kaloPayPaymentService.RefreshAsync(topup.KaloPayPaymentId, cancellationToken))
                {
                    topup = await FindTopupAsync(topupCode, userId, cancellationToken) ?? topup;
                }
            }
            catch (KaloPayException ex)
            {
                _logger.LogWarning("[KaloPay] Hỏi trạng thái nạp credit {TopupCode} thất bại: {Error}", topupCode, ex.Message);
            }
        }

        var userCredits = await _context.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.Credits)
            .FirstOrDefaultAsync(cancellationToken);

        return Ok(new
        {
            topupCode = topup.TopupCode,
            status = topup.Status.ToString(),
            isPaid = topup.Status == CreditTopupStatus.Paid,
            credits = topup.Credits,
            paidAt = topup.PaidAt,
            userCredits
        });
    }

    // No tracking: the Kalo Pay service updates top-ups with ExecuteUpdate, which a tracked instance would hide.
    private Task<CreditTopup?> FindTopupAsync(string topupCode, Guid userId, CancellationToken cancellationToken) =>
        _context.CreditTopups.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TopupCode == topupCode && t.UserId == userId, cancellationToken);

    public class ConfirmCreditTestRequest
    {
        public Guid UserId { get; set; }
        public int CreditsToAdd { get; set; }
    }

    // Grants credits without any payment: only on a local Development machine that opted in explicitly
    // (PaymentSettings:AllowSimulation=true), same rule as PaymentsController. Anywhere else it answers 404.
    [HttpPost("confirm-test")]
    public async Task<IActionResult> ConfirmCreditTest([FromBody] ConfirmCreditTestRequest request, CancellationToken cancellationToken)
    {
        if (!(_environment.IsDevelopment() && _configuration.GetValue<bool>("PaymentSettings:AllowSimulation")))
            return NotFound();

        var user = await _context.Users.FindAsync(new object[] { request.UserId }, cancellationToken);
        if (user == null)
        {
            return NotFound(new { message = "Không tìm thấy người dùng." });
        }

        user.Credits += request.CreditsToAdd;
        await _context.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            success = true,
            userId = user.Id,
            newCredits = user.Credits,
            message = $"Đã nạp thành công {request.CreditsToAdd} credits vào tài khoản."
        });
    }
}
