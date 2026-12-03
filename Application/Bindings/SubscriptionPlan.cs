using Database.Models;

namespace Application.Bindings;

/// <summary>
/// What the worker should subscribe to and what it should do with what arrives.
/// </summary>
/// <remarks>
/// This is the whole of the worker's configuration decision, pulled out of the streaming loop so it can be
/// unit tested on its own.
/// </remarks>
public sealed record SubscriptionPlan {
    /// <summary>
    /// The Pub/Sub topic for the Primary Channel, or null when no Primary Channel has been selected.
    /// </summary>
    public string? TopicName { get; init; }

    /// <summary>The Primary Channel's full name, for logging. Null when there is no Primary Channel.</summary>
    public string? ChannelFullName { get; init; }

    /// <summary>The Primary Channel's local ID, which its Checkpoint is saved against. Null when there is none.</summary>
    public int? ChannelId { get; init; }

    /// <summary>Where in the Primary Channel's stream the worker begins.</summary>
    public StartPosition StartPosition { get; init; } = StartPosition.Latest;

    /// <summary>
    /// The Active Bindings for the Entities this channel carries, keyed by Salesforce Avro Schema Id.
    /// </summary>
    /// <remarks>
    /// Keyed by Schema Id because that is the only identifier an incoming event carries. Incomplete and
    /// Inactive Bindings are absent, so an event for one is skipped rather than written somewhere the user
    /// did not choose.
    /// </remarks>
    public Dictionary<string, CDCSchema> ActiveBindingsBySchemaId { get; init; } = [];

    /// <summary>
    /// True when there is an Org Connection that has authenticated at least once and knows its org.
    /// </summary>
    /// <remarks>
    /// Checked alongside <see cref="HasChannel"/> and treated the same way: no connection means idle and
    /// wait, not fail. The worker cannot open a stream without a token or a tenant id, and a fresh install
    /// legitimately has neither.
    /// </remarks>
    public bool HasConnection { get; init; }

    /// <summary>True when there is a Primary Channel to subscribe to.</summary>
    public bool HasChannel => !string.IsNullOrWhiteSpace(TopicName);

    /// <summary>
    /// The Target Connection's state, or null when none is configured.
    /// </summary>
    /// <remarks>
    /// The state rather than a boolean, because the worker treats the three non-streaming situations
    /// differently: absent and Incomplete wait for the user, since nothing will change without them; Failed
    /// retries on its own, since a database that went away usually comes back.
    /// </remarks>
    public ConnectionState? TargetConnectionState { get; init; }

    /// <summary>True when the Target Connection has been proved and nothing has failed since.</summary>
    public bool HasTargetDatabase => TargetConnectionState == ConnectionState.Connected;

    /// <summary>Builds the plan the worker uses when nothing is configured yet.</summary>
    public static SubscriptionPlan Empty => new();
}
