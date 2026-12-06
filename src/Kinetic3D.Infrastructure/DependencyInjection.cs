using System;
using System.Net.Http.Headers;
using Kinetic3D.Application.Common.Interfaces;
using Kinetic3D.Application.Common.Payments;
using Kinetic3D.Infrastructure.Persistence;
using Kinetic3D.Infrastructure.Services;
using Kinetic3D.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kinetic3D.Infrastructure
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
        {
            var dataSourceBuilder = new NpgsqlDataSourceBuilder(configuration.GetConnectionString("DefaultConnection"));
            dataSourceBuilder.EnableDynamicJson();
            var dataSource = dataSourceBuilder.Build();

            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseNpgsql(
                    dataSource,
                    b => b.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName)));

            services.AddScoped<IApplicationDbContext>(provider => provider.GetRequiredService<ApplicationDbContext>());

            services.Configure<MinioSettings>(configuration.GetSection("MinioSettings"));
            services.Configure<MeilisearchSettings>(configuration.GetSection("MeilisearchSettings"));
            services.Configure<JwtSettings>(configuration.GetSection("JwtSettings"));

            services.AddScoped<IStorageService, MinioStorageService>();
            services.AddScoped<ISearchService, MeilisearchService>();
            services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();
            services.AddScoped<ICurrentUserService, CurrentUserService>();

            services.AddScoped<ITelegramNotificationService, TelegramNotificationService>();

            // Kalo CRM sync: singleton because its fire-and-forget work outlives the request scope.
            services.Configure<KaloSettings>(configuration.GetSection("KaloSettings"));
            services.AddHttpClient(KaloSyncService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(5));
            services.AddSingleton<IKaloSyncService, KaloSyncService>();

            AddPayments(services, configuration);

            return services;
        }

        // Payment provider switch (PaymentSettings:Provider = Casso | KaloPay). Misconfiguration stops the app at startup.
        private static void AddPayments(IServiceCollection services, IConfiguration configuration)
        {
            var provider = configuration["PaymentSettings:Provider"]?.Trim();
            if (!string.IsNullOrEmpty(provider)
                && !string.Equals(provider, PaymentProviders.Casso, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(provider, PaymentProviders.KaloPay, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("PaymentSettings:Provider must be Casso or KaloPay (PAYMENT_PROVIDER).");
            }
            services.Configure<PaymentSettings>(configuration.GetSection("PaymentSettings"));

            var kaloPay = configuration.GetSection("KaloPaySettings").Get<KaloPaySettings>() ?? new KaloPaySettings();
            var useKaloPay = string.Equals(provider, PaymentProviders.KaloPay, StringComparison.OrdinalIgnoreCase);
            // Also validated when only partly set under Casso, so pending Kalo Pay payments keep being confirmed after a switch back.
            if (useKaloPay || kaloPay.IsConfigured)
            {
                kaloPay.Validate();
            }
            services.Configure<KaloPaySettings>(configuration.GetSection("KaloPaySettings"));

            services.AddMemoryCache();
            services.AddHttpClient<IKaloPayClient, KaloPayClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                if (!kaloPay.IsConfigured) return;

                client.BaseAddress = new Uri(kaloPay.BaseUrl.Trim().TrimEnd('/') + "/");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", kaloPay.ApiKey.Trim());
            });
            services.AddScoped<IKaloPayPaymentService, KaloPayPaymentService>();
        }
    }
}
