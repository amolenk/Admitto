using Amolenk.Admitto.Api.Tests.Infrastructure.Api;
using Amolenk.Admitto.Testing.Infrastructure.Hosting;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Amolenk.Admitto.Api.Tests.Infrastructure.Hosting;

public sealed class EndToEndTestAppHost() : DistributedApplicationFactory(typeof(Projects.Admitto_AppHost))
{
    public DistributedApplication Application { get; private set; } = null!;

    protected override void OnBuilderCreating(
        DistributedApplicationOptions applicationOptions,
        HostApplicationBuilderSettings hostOptions)
    {
        hostOptions.Args = ["DcpPublisher:ResourceNameSuffix=test"];
        hostOptions.EnvironmentName = "EndToEndTesting";
    }

    protected override void OnBuilding(DistributedApplicationBuilder applicationBuilder)
    {
        applicationBuilder
            .ReplaceVolumeMounts()
            .ResetContainerLifetimes();

        // Exercise the real recurring reconfirmation worker without hour-long E2E waits.
        var worker = applicationBuilder.Resources.OfType<ProjectResource>().Single(r => r.Name == "worker");
        applicationBuilder.CreateResourceBuilder(worker)
            .WithEnvironment("Email__Reconfirmation__Interval", "00:01:00");

        applicationBuilder.Services.AddHttpClient("AdmittoApi")
            .ConfigureHttpClient(client => { client.BaseAddress = Application.GetEndpoint("api"); })
            .AddHttpMessageHandler(() =>
            {
                // For the Admitto API, we need to specify the Keycloak endpoint to get the access token.
                // By default, the AccessTokenHandler will use the base URL of the executing request.
                var keycloakEndpoint = Application.GetEndpoint("keycloak").ToString();

                var accessTokenOptions = new AccessTokenOptions
                {
                    TokenPath = "/realms/admitto/protocol/openid-connect/token",
                    ClientId = "admitto-test-runner",
                    Username = "alice",
                    Password = "alice"
                };

                return new AccessTokenHandler(accessTokenOptions, keycloakEndpoint);
            });

        applicationBuilder.Services.AddHttpClient("AdmittoApiPublic")
            .ConfigureHttpClient(client => { client.BaseAddress = Application.GetEndpoint("api"); });

        applicationBuilder.Services.AddHttpClient("MailDev")
            .ConfigureHttpClient(client => { client.BaseAddress = Application.GetEndpoint("maildev"); });

        applicationBuilder.Services.AddHttpClient("AdmittoApiBob")
            .ConfigureHttpClient(client => { client.BaseAddress = Application.GetEndpoint("api"); })
            .AddHttpMessageHandler(() =>
            {
                var keycloakEndpoint = Application.GetEndpoint("keycloak").ToString();

                var accessTokenOptions = new AccessTokenOptions
                {
                    TokenPath = "/realms/admitto/protocol/openid-connect/token",
                    ClientId = "admitto-test-runner",
                    Username = "bob",
                    Password = "bob"
                };

                return new AccessTokenHandler(accessTokenOptions, keycloakEndpoint);
            });
    }

    protected override void OnBuilt(DistributedApplication application)
    {
        Application = application;
    }
}
