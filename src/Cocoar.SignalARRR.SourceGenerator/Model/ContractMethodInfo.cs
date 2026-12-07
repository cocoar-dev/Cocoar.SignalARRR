using System;
using Cocoar.SignalARRR.SourceGenerator.Helpers;

namespace Cocoar.SignalARRR.SourceGenerator.Model;

internal readonly struct ContractMethodInfo : IEquatable<ContractMethodInfo> {
    public string Name { get; }
    /// <summary>The name the member is addressed by on the wire — [MessageName] if present, else <see cref="Name"/>.</summary>
    public string WireName { get; }
    public ReturnTypeCategory ReturnCategory { get; }
    public bool IsDurable { get; }
    /// <summary>The return type and its element type without nullable annotations: for typeof and the wire.</summary>
    public string ReturnTypeFullName { get; }
    public string? ElementTypeFullName { get; }
    /// <summary>The same with the nullable annotations the contract declares: for the proxy that implements it.</summary>
    public string ReturnTypeSignature { get; }
    public string? ElementTypeSignature { get; }
    public EquatableArray<ContractParameterInfo> Parameters { get; }
    public EquatableArray<string> TypeParameterNames { get; }
    /// <summary>Declared by an interface the contract inherits rather than by the contract itself.</summary>
    public bool IsInherited { get; }
    /// <summary>The interface that declares the method, fully qualified.</summary>
    public string DeclaringInterface { get; }

    public ContractMethodInfo(
        string name,
        string wireName,
        ReturnTypeCategory returnCategory,
        bool isDurable,
        string returnTypeFullName,
        string? elementTypeFullName,
        string returnTypeSignature,
        string? elementTypeSignature,
        EquatableArray<ContractParameterInfo> parameters,
        EquatableArray<string> typeParameterNames,
        bool isInherited,
        string declaringInterface) {
        Name = name;
        WireName = wireName;
        ReturnCategory = returnCategory;
        IsDurable = isDurable;
        ReturnTypeFullName = returnTypeFullName;
        ElementTypeFullName = elementTypeFullName;
        ReturnTypeSignature = returnTypeSignature;
        ElementTypeSignature = elementTypeSignature;
        Parameters = parameters;
        TypeParameterNames = typeParameterNames;
        IsInherited = isInherited;
        DeclaringInterface = declaringInterface;
    }

    public bool Equals(ContractMethodInfo other) =>
        Name == other.Name &&
        WireName == other.WireName &&
        ReturnCategory == other.ReturnCategory &&
        IsDurable == other.IsDurable &&
        ReturnTypeFullName == other.ReturnTypeFullName &&
        ElementTypeFullName == other.ElementTypeFullName &&
        ReturnTypeSignature == other.ReturnTypeSignature &&
        ElementTypeSignature == other.ElementTypeSignature &&
        Parameters.Equals(other.Parameters) &&
        TypeParameterNames.Equals(other.TypeParameterNames) &&
        IsInherited == other.IsInherited &&
        DeclaringInterface == other.DeclaringInterface;

    public override bool Equals(object? obj) => obj is ContractMethodInfo other && Equals(other);

    public override int GetHashCode() {
        var hash = HashCombine.Of(Name);
        hash = HashCombine.Combine(hash, HashCombine.Of(WireName));
        hash = HashCombine.Combine(hash, (int)ReturnCategory);
        hash = HashCombine.Combine(hash, IsDurable ? 1 : 0);
        hash = HashCombine.Combine(hash, HashCombine.Of(ReturnTypeFullName));
        hash = HashCombine.Combine(hash, HashCombine.Of(ElementTypeFullName));
        hash = HashCombine.Combine(hash, HashCombine.Of(ReturnTypeSignature));
        hash = HashCombine.Combine(hash, HashCombine.Of(ElementTypeSignature));
        hash = HashCombine.Combine(hash, Parameters.GetHashCode());
        hash = HashCombine.Combine(hash, TypeParameterNames.GetHashCode());
        hash = HashCombine.Combine(hash, IsInherited ? 1 : 0);
        hash = HashCombine.Combine(hash, HashCombine.Of(DeclaringInterface));
        return hash;
    }
}