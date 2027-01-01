using Application.Bindings;
using Application.Connections;
using Application.Targets;
using Application.Usage;
using Database.Repositories.Interfaces;
using DTO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Salesforce;
using Salesforce.Auth;
using Salesforce.Usage;
using System.ComponentModel.DataAnnotations;

namespace StarPush.Tests;

/// <summary>What Disconnect forgets beyond the App Database.</summary>
public class OrgConnectionDisconnectTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IOrgConnectionRepository _repository = Substitute.For<IOrgConnectionRepository>();
    private readonly FakeTimeProvider _time = new();
    private readonly ApiUsageTracker _tracker;
    private readonly OrgConnectionService _service;

    public OrgConnectionDisconnectTests() {
        _repository.CountOrgScopedStateAsync(Arg.Any<CancellationToken>()).Returns(new OrgScopedStateCounts { Bindings = 2 });
        _repository.DeleteConnectionAndOrgScopedStateAsync(Arg.Any<CancellationToken>())
            .Returns(new OrgScopedStateCounts { Bindings = 2 });

        _tracker = new ApiUsageTracker(_time);
        _tracker.RecordReading(10, 100, _tracker.Epoch);
        _tracker.CountCall(ApiCallCategory.Writeback, _tracker.Epoch);

        _service = new OrgConnectionService(_repository, Substitute.For<IOrgConnectionProvider>(),
            Substitute.For<ISecretProtector>(), Substitute.For<ISalesforceTokenClient>(),
            Substitute.For<ISalesforceBootstrapClient>(), Substitute.For<IBootstrapStateStore>(),
            Substitute.For<IOrgSelfConfigurator>(), Substitute.For<IConfigurationChangeSignal>(),
            Substitute.For<ITargetConnectionProvider>(),
            new ApiUsageService(_tracker, Substitute.For<IServiceScopeFactory>(), _time, NullLogger<ApiUsageService>.Instance),
            Options.Create(new SalesforceConfig()), NullLogger<OrgConnectionService>.Instance, _time);
    }

    [Fact]
    public async Task Disconnect_ForgetsTheOrgsApiUsageAndOurShareOfIt() {
        await _service.DisconnectAsync(new ConfirmDisconnectDTO { ExpectedBindings = 2 }, Ct);

        Assert.Null(_tracker.Read().Reading);
        Assert.Equal(0, _tracker.Read().Writeback);
    }

    [Fact]
    public async Task ARefusedDisconnect_ForgetsNothing() {
        await Assert.ThrowsAsync<ValidationException>(() => _service.DisconnectAsync(new ConfirmDisconnectDTO(), Ct));

        Assert.Equal(10, _tracker.Read().Reading?.Used);
        Assert.Equal(1, _tracker.Read().Writeback);
    }
}
