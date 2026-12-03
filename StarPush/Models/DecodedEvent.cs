using Avro;
using Avro.Generic;
using com.sforce.eventbus;
using Database.Models;
using GrpcClient;

namespace StarPush.Models;

/// <summary>One event, decoded and routed, ready for its strategy.</summary>
internal sealed record DecodedEvent(ConsumerEvent Source, CDCSchema Binding, GenericRecord Record, Schema Schema,
    ChangeType ChangeType, IReadOnlyList<string> RecordIds);
