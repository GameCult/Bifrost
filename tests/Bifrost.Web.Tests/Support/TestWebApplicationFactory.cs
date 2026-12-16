using Bifrost.Web.Data;
using Bifrost.Web.Features.Patronage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Net;

namespace Bifrost.Web.Tests.Support;

public class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    // One root for every factory: EF caches a service provider per root, and warns past twenty.
    private static readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = $"bifrost-tests-{Guid.NewGuid():N}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.ConfigureAppConfiguration((_, configurationBuilder) =>
        {
            configurationBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bootstrap:AdminGitHubLogins:0"] = "test-admin",
                ["GitHubOAuth:ClientId"] = "configured-for-tests",
                ["GitHubOAuth:ClientSecret"] = "configured-for-tests",
                ["GitHubApp:WebhookSecret"] = "test-webhook-secret",
                ["GitHubApp:PrivateKeyPem"] = "test-private-key",
                ["GitHubApp:AppId"] = "1",
                ["ConceptVotes:CastPermits"] = "100000",
                ["ConceptVotes:MintPermits"] = "100000",
                ["MindIntake:Permits"] = "100000",
                ["Bifrost:Registration:Captcha:Difficulty"] = "4",
                ["Bifrost:Registration:Limits:PerAddressPermits"] = "100000",
                ["Host:PublicBaseUrl"] = "https://localhost",
                ["Host:ExpectedHost"] = "localhost",
                ["Host:RequireStrictHostValidation"] = "false",
                ["Heimdall:PatronSupportIntakeSecret"] = "test-heimdall-intake-secret",
                ["Stripe:EnableCheckout"] = "true",
                ["Stripe:SecretKey"] = "sk_test_configured",
                ["Stripe:WebhookSecret"] = "whsec_test_webhook_secret",
                ["Stripe:GeneralPatronageGitHubLogin"] = "test-admin",
                ["Stripe:SuccessUrl"] = "https://velvet.gamecult.org/?patronage=success",
                ["Stripe:CancelUrl"] = "https://velvet.gamecult.org/?patronage=cancelled"
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll(typeof(DbContextOptions<BifrostDbContext>));
            services.RemoveAll<BifrostDbContext>();

            services.AddDbContext<BifrostDbContext>(options =>
            {
                options.UseInMemoryDatabase(_databaseName, _databaseRoot);
            });

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                TestAuthHandler.SchemeName,
                _ => { });

            services.PostConfigure<CookieAuthenticationOptions>(
                CookieAuthenticationDefaults.AuthenticationScheme,
                options =>
                {
                    options.LoginPath = "/auth/sign-in";
                    options.AccessDeniedPath = "/Membership/Status";
                });

            services.RemoveAll<StripeCheckoutService>();
            services.AddTransient(serviceProvider =>
            {
                var client = new HttpClient(new TestStripeCheckoutHandler())
                {
                    BaseAddress = new Uri("https://api.stripe.test/")
                };

                return new StripeCheckoutService(
                    client,
                    serviceProvider.GetRequiredService<BifrostDbContext>(),
                    serviceProvider.GetRequiredService<IOptions<Bifrost.Web.Configuration.StripeOptions>>(),
                    serviceProvider.GetRequiredService<IOptions<Bifrost.Web.Configuration.BifrostHostOptions>>());
            });
        });
    }

    private sealed class TestStripeCheckoutHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri?.PathAndQuery != "/v1/checkout/sessions")
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{}")
                };
            }

            var hasVelvetMetadata =
                form.Contains("metadata%5Bpurpose%5D=general_patronage", StringComparison.Ordinal) &&
                form.Contains("metadata%5Bledger%5D=bifrost", StringComparison.Ordinal) &&
                form.Contains("metadata%5Bproject%5D=velvet", StringComparison.Ordinal) &&
                form.Contains("metadata%5Bitem%5D=velvet-room", StringComparison.Ordinal) &&
                form.Contains("metadata%5Bbifrost_user_account_id%5D=", StringComparison.Ordinal);

            if (hasVelvetMetadata)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "id": "cs_test_velvet",
                          "url": "https://checkout.stripe.com/c/pay/cs_test_velvet"
                        }
                        """)
                };
            }

            var hasCultCoinMetadata =
                form.Contains("line_items%5B0%5D%5Bprice_data%5D%5Bcurrency%5D=eur", StringComparison.Ordinal) &&
                form.Contains("metadata%5Bpurpose%5D=cultcoin_checkout", StringComparison.Ordinal) &&
                form.Contains("metadata%5Bbifrost_user_account_id%5D=", StringComparison.Ordinal) &&
                form.Contains("payment_intent_data%5Bmetadata%5D%5Bpurpose%5D=cultcoin_checkout", StringComparison.Ordinal) &&
                form.Contains("payment_intent_data%5Bmetadata%5D%5Bbifrost_user_account_id%5D=", StringComparison.Ordinal);

            if (hasCultCoinMetadata)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "id": "cs_test_cultcoin",
                          "url": "https://checkout.stripe.com/c/pay/cs_test_cultcoin"
                        }
                        """)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{}")
            };
        }
    }
}
