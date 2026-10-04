using Lupira.Testing.Postgres;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace LupiraMtgApi.IntegrationTests;

/// <summary>
/// Hosts the real app against an ephemeral Postgres (Testcontainers). Runs in <c>Development</c> so EF migrations
/// auto-apply on boot and Marten auto-creates its schema. MinIO + FlorenceApi get dummy config — the smoke tests
/// exercise only boot, health, OpenAPI, and the auth gate, none of which reach those upstreams.
/// </summary>
public sealed class MtgApiTestFactory : LupiraApiFactory<Program>
{
    public MtgApiTestFactory()
    {
        Environment.SetEnvironmentVariable("Minio__Endpoint", "localhost:9000");
        Environment.SetEnvironmentVariable("Minio__AccessKey", "test");
        Environment.SetEnvironmentVariable("Minio__SecretKey", "testsecret");
        Environment.SetEnvironmentVariable("Minio__Bucket", "test");
        Environment.SetEnvironmentVariable("Florence__Url", "http://localhost:9");
        Environment.SetEnvironmentVariable("Florence__ApiKey", "test");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // Reconfigure JwtBearer to validate locally-minted HS256 tokens against a fixed key/issuer
        // instead of fetching Authentik's JWKS — so the auth path is exercised offline. Clearing
        // Authority + supplying an empty Configuration stops the handler reaching for OIDC metadata.
        builder.ConfigureTestServices(services =>
        {
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Authority = null;
                options.RequireHttpsMetadata = false;
                options.Configuration = new OpenIdConnectConfiguration();
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = TestTokens.Issuer,
                    ValidateAudience = true,
                    ValidAudience = TestTokens.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = TestTokens.SigningKey,
                    ValidateLifetime = true,
                };
            });
        });
    }
}
