using Application.Services;
using Database.Models;
using Database.Repositories.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Salesforce;
using Salesforce.Auth;
using Salesforce.Clients;

namespace StarPush.Tests.Support;

internal sealed class PlatformEventChannelHarness {
    public IPlatformEventChannelRepository Repo { get; }
    public PlatformEventService Service { get; }
    public bool CalledSalesforce => _handler.WasCalled;

    private readonly BlockingHttpHandler _handler = new();

    public PlatformEventChannelHarness() {
        Repo = Substitute.For<IPlatformEventChannelRepository>();
        Repo.GetChannelsAsync(Arg.Any<CancellationToken>()).Returns(new List<PlatformEventChannelEntity>());

        var config = Options.Create(new SalesforceConfig { ApiVersion = "61.0" });

        // The org's host is resolved per request now, so it comes from the credential source rather than
        // configuration. A stub value is enough: no test here is allowed to reach the wire.
        var connections = Substitute.For<IOrgConnectionSource>();
        connections.GetOrgUrlAsync(Arg.Any<CancellationToken>()).Returns("https://example.my.salesforce.com");

        var toolingClient = new SalesforceToolingClient(
            new HttpClient(_handler),
            connections,
            config,
            NullLogger<SalesforceToolingClient>.Instance);

        Service = new PlatformEventService(toolingClient, Repo, Substitute.For<IMetaRepository>(),
            Substitute.For<Application.Bindings.IConfigurationChangeSignal>(), NullLogger<PlatformEventService>.Instance);
    }

    public void WithChannel(PlatformEventChannelEntity channel) =>
        Repo.GetChannelByIdAsync(channel.Id, Arg.Any<CancellationToken>()).Returns(channel);

    public void WithMember(PlatformEventChannelMemberEntity member) =>
        Repo.GetMemberByIdAsync(member.Id, Arg.Any<CancellationToken>()).Returns(member);
}
