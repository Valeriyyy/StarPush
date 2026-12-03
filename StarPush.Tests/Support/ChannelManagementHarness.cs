using Application.Bindings;
using Application.Services;
using Database.Models;
using Database.Repositories.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Salesforce;
using Salesforce.Auth;
using Salesforce.Clients;
using System.Net;

namespace StarPush.Tests.Support;

/// <summary>
/// The real service over an in-memory Mirror, a substituted Binding store and worker signal, and a scripted
/// Tooling API.
/// </summary>
internal sealed class ChannelManagementHarness {
    public InMemoryChannelMirror Mirror { get; } = new();
    public IMetaRepository Meta { get; } = Substitute.For<IMetaRepository>();
    public IConfigurationChangeSignal Signal { get; } = Substitute.For<IConfigurationChangeSignal>();
    public FakeTooling Tooling { get; } = new();
    public PlatformEventService Service { get; }

    public ChannelManagementHarness() {
        var connections = Substitute.For<IOrgConnectionSource>();
        connections.GetOrgUrlAsync(Arg.Any<CancellationToken>()).Returns("https://example.my.salesforce.com");

        var toolingClient = new SalesforceToolingClient(new HttpClient(Tooling), connections,
            Options.Create(new SalesforceConfig { ApiVersion = "61.0" }),
            NullLogger<SalesforceToolingClient>.Instance);

        Service = new PlatformEventService(toolingClient, Mirror, Meta, Signal,
            NullLogger<PlatformEventService>.Instance);
    }

    public PlatformEventChannelEntity WithChannel(PlatformEventChannelEntity channel) => Mirror.Add(channel);

    public PlatformEventChannelMemberEntity WithMember(PlatformEventChannelMemberEntity member) => Mirror.Add(member);

    public CDCSchema WithBinding(CDCSchema binding) {
        Meta.GetSchemaByEntityName(binding.EntityName).Returns(binding);
        Meta.GetSchemaById(binding.Id).Returns(binding);
        return binding;
    }

    public void ScriptMemberRead(PlatformEventChannelEntity channel, string entity, string sfId) =>
        Tooling.On(HttpMethod.Get, $"sobjects/PlatformEventChannelMember/{sfId}", HttpStatusCode.OK,
            ChannelManagementTests.SalesforceMember(channel, entity, sfId));

    /// <summary>
    /// Scripts the composite create's answer, one entry per subrequest: an id for a member Salesforce
    /// created, or an error code for one it refused.
    /// </summary>
    public void ScriptCompositeCreate(params (string? SfId, string? ErrorCode)[] results) =>
        Tooling.On(HttpMethod.Post, "tooling/composite", HttpStatusCode.OK, new {
            compositeResponse = results.Select((r, i) => r.SfId is not null
                ? (object)new {
                    referenceId = $"member{i}", httpStatusCode = 201,
                    body = new { id = r.SfId, success = true, errors = Array.Empty<object>() }
                }
                : new {
                    referenceId = $"member{i}", httpStatusCode = 400,
                    body = new[] { new { errorCode = r.ErrorCode, message = $"{r.ErrorCode}: refused" } }
                }).ToArray()
        });

    /// <summary>
    /// Scripts the duplicate check a create starts with, and either Salesforce creating the channel or
    /// finding it already there.
    /// </summary>
    public void ScriptChannelCreate(PlatformEventChannelEntity channel, bool alreadyInSalesforce) {
        Tooling.On(HttpMethod.Get, $"WHERE DeveloperName = '{channel.DeveloperName}'", HttpStatusCode.OK, new {
            totalSize = alreadyInSalesforce ? 1 : 0, done = true,
            records = alreadyInSalesforce ? new[] { new { Id = channel.SfId } } : []
        });
        Tooling.On(HttpMethod.Post, "sobjects/PlatformEventChannel", HttpStatusCode.Created,
            new { id = channel.SfId, success = true, errors = Array.Empty<object>() });
        Tooling.On(HttpMethod.Get, $"sobjects/PlatformEventChannel/{channel.SfId}", HttpStatusCode.OK, new {
            Id = channel.SfId, channel.FullName, channel.DeveloperName, channel.MasterLabel, channel.ChannelType
        });
    }

    /// <summary>
    /// Scripts what Salesforce holds for a Resync: the channels, and for each the Entities it carries.
    /// </summary>
    public void ScriptOrg(params (PlatformEventChannelEntity Channel, string[] Entities)[] org) {
        Tooling.On(HttpMethod.Get, "FROM PlatformEventChannel ORDER BY DeveloperName", HttpStatusCode.OK, new {
            totalSize = org.Length, done = true,
            records = org.Select(o => new { Id = o.Channel.SfId }).ToArray()
        });

        var memberIndex = 0;
        foreach (var (channel, entities) in org) {
            Tooling.On(HttpMethod.Get, $"sobjects/PlatformEventChannel/{channel.SfId}", HttpStatusCode.OK, new {
                Id = channel.SfId, channel.FullName, channel.DeveloperName, channel.MasterLabel, channel.ChannelType
            });

            var sfIds = entities.Select(e =>
                Mirror.Members.FirstOrDefault(m => m.ChannelId == channel.Id && m.SelectedEntity == e)?.SfId
                ?? $"0v8ORG{memberIndex++:D10}").ToList();
            Tooling.On(HttpMethod.Get, $"WHERE EventChannel = '{channel.SfId}'", HttpStatusCode.OK, new {
                totalSize = sfIds.Count, done = true, records = sfIds.Select(id => new { Id = id }).ToArray()
            });
            for (var i = 0; i < entities.Length; i++) {
                ScriptMemberRead(channel, entities[i], sfIds[i]);
            }
        }
    }
}
