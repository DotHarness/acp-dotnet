using System.Text.Json;

namespace Acp.ProtocolGen;

public sealed record ContractIr(
    int ProtocolVersion,
    IReadOnlyDictionary<string, TypeIr> Types,
    IReadOnlyList<MethodIr> Methods);

public sealed record TypeIr(string Name, JsonElement Schema, IReadOnlyList<string> References);

public sealed record MethodIr(string Lane, string Name, string ParameterType, string? ResultType);
