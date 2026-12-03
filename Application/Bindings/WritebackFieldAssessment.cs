using Database.Models;
using Salesforce.Writeback;

namespace Application.Bindings;

/// <summary>One Field Mapping, judged for Writeback.</summary>
internal sealed record WritebackFieldAssessment(MappedField Mapping, ColumnMetadata Column, SObjectField? SalesforceField,
    FieldDirection Chosen, FieldDirection Effective, bool Forced, string? Reason);
