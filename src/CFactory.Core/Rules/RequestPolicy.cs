namespace CFactory.Core;

/// <summary>
/// Minimal identity of one captured rule occurrence. Position is a zero-based index in the
/// canonical inventory and must be interpreted with the aggregate policy revision.
/// Revision is the content revision of this definition, not the aggregate revision.
/// </summary>
public sealed record RuleDefinitionReference(int Position, string Id, string Revision);
