using System;
using System.Collections.Generic;

namespace CoreAI.CodeEditing
{
    public enum CodeApiMemberKind
    {
        Property,
        Method,
        Function,
        Event,
        Callback,
        Constructor,
        Constant
    }

    /// <summary>One member of an API type. Static members belong to the global table (<c>Vector3.new</c>).</summary>
    public sealed class CodeApiMember
    {
        public CodeApiMember(string name, CodeApiMemberKind kind, bool isStatic = false, string parameters = null,
            string valueType = null, string summary = null, bool unavailable = false, bool deprecated = false,
            string owner = null, bool unavailableInContext = false)
            : this(name: name, kind: kind, isStatic: isStatic, parameters: parameters, valueType: valueType,
                summary: summary, unavailable: unavailable, deprecated: deprecated, owner: owner,
                unavailableInContext: unavailableInContext, unavailableOnInvocation: false)
        {
        }

        internal CodeApiMember(string name, CodeApiMemberKind kind, bool isStatic, string parameters,
            string valueType, string summary, bool unavailable, bool deprecated, string owner,
            bool unavailableInContext, bool unavailableOnInvocation)
        {
            UnavailableInContext = unavailableInContext;
            UnavailableOnInvocation = unavailableOnInvocation;
            if (string.IsNullOrEmpty(value: name))
                throw new ArgumentException(message: "A member name is required.", paramName: nameof(name));
            Name = name;
            Kind = kind;
            IsStatic = isStatic;
            Parameters = parameters;
            ValueType = valueType ?? "";
            Summary = summary ?? "";
            IsUnavailable = unavailable;
            IsDeprecated = deprecated;
            Owner = owner ?? "";
        }

        public string Name { get; }
        public CodeApiMemberKind Kind { get; }
        public bool IsStatic { get; }

        /// <summary><c>name: Type, name: Type = default</c>; null when the reference has no parameter data.</summary>
        public string Parameters { get; }

        /// <summary>A property's type or a call's return type; empty when unknown or nothing.</summary>
        public string ValueType { get; }

        public string Summary { get; }

        /// <summary>A known member that answers with a loud stub on this platform.</summary>
        public bool IsUnavailable { get; }

        public bool IsDeprecated { get; }

        /// <summary>Implemented, but refused in this context (authority); implies <see cref="IsUnavailable"/>.</summary>
        public bool UnavailableInContext { get; }

        /// <summary>The member can be read as a function and refuses invocation.</summary>
        public bool UnavailableOnInvocation { get; }

        /// <summary>The declaring type.</summary>
        public string Owner { get; }

        public bool IsCallable => Kind == CodeApiMemberKind.Method || Kind == CodeApiMemberKind.Function ||
                                  Kind == CodeApiMemberKind.Constructor || Kind == CodeApiMemberKind.Callback;
    }

    public enum CodeApiTypeKind
    {
        Class,
        Datatype,
        Library
    }

    /// <summary>An API type with lazily built members; inheritance follows <see cref="BaseName"/>.</summary>
    public sealed class CodeApiType
    {
        private readonly Func<IReadOnlyList<CodeApiMember>> _memberFactory;
        private IReadOnlyList<CodeApiMember> _members;

        public CodeApiType(string name, CodeApiTypeKind kind, string baseName = null,
            Func<IReadOnlyList<CodeApiMember>> members = null, bool creatable = false, bool service = false,
            bool unavailable = false, bool deprecated = false, string summary = null)
        {
            if (string.IsNullOrEmpty(value: name))
                throw new ArgumentException(message: "A type name is required.", paramName: nameof(name));
            Name = name;
            Kind = kind;
            BaseName = string.IsNullOrEmpty(value: baseName) ? null : baseName;
            _memberFactory = members;
            IsCreatable = creatable;
            IsService = service;
            IsUnavailable = unavailable;
            IsDeprecated = deprecated;
            Summary = summary ?? "";
        }

        public string Name { get; }
        public CodeApiTypeKind Kind { get; }
        public string BaseName { get; }
        public bool IsCreatable { get; }
        public bool IsService { get; }

        /// <summary>Known to the reference but not implemented on this platform.</summary>
        public bool IsUnavailable { get; }

        public bool IsDeprecated { get; }
        public string Summary { get; }

        /// <summary>Members declared on this type, built on first use.</summary>
        public IReadOnlyList<CodeApiMember> DeclaredMembers =>
            _members ??= _memberFactory?.Invoke() ?? Array.Empty<CodeApiMember>();

        private Dictionary<string, List<CodeApiMember>> _byName;

        /// <summary>Declared members named <paramref name="name"/> (overloads in order), from a lazily built index.</summary>
        internal List<CodeApiMember> DeclaredNamed(string name)
        {
            if (_byName == null)
            {
                Dictionary<string, List<CodeApiMember>> index = new(comparer: StringComparer.Ordinal);
                foreach (CodeApiMember member in DeclaredMembers)
                {
                    if (!index.TryGetValue(key: member.Name, value: out List<CodeApiMember> list))
                    {
                        list = new List<CodeApiMember>();
                        index.Add(key: member.Name, value: list);
                    }

                    list.Add(item: member);
                }

                _byName = index;
            }

            return _byName.TryGetValue(key: name ?? "", value: out List<CodeApiMember> named) ? named : null;
        }
    }

    public enum CodeApiGlobalKind
    {
        /// <summary>A global function such as <c>print</c>.</summary>
        Function,

        /// <summary>A global value of an API type, such as <c>workspace</c>.</summary>
        Value,

        /// <summary>A global table of static members: a library (<c>string</c>) or a datatype (<c>Vector3</c>).</summary>
        Table,

        /// <summary>The enum root, <c>Enum</c>.</summary>
        EnumRoot
    }

    /// <summary>One global name the completion and the highlighter know.</summary>
    public sealed class CodeApiGlobal
    {
        public CodeApiGlobal(string name, CodeApiGlobalKind kind, string typeName = null, string parameters = null,
            string returnType = null, string summary = null, bool unavailable = false)
        {
            if (string.IsNullOrEmpty(value: name))
                throw new ArgumentException(message: "A global name is required.", paramName: nameof(name));
            Name = name;
            Kind = kind;
            TypeName = typeName ?? "";
            Parameters = parameters;
            ReturnType = returnType ?? "";
            Summary = summary ?? "";
            IsUnavailable = unavailable;
        }

        public string Name { get; }
        public CodeApiGlobalKind Kind { get; }

        /// <summary>The value's type (for <see cref="CodeApiGlobalKind.Value"/>) or the table's type.</summary>
        public string TypeName { get; }

        public string Parameters { get; }
        public string ReturnType { get; }
        public string Summary { get; }
        public bool IsUnavailable { get; }
    }

    /// <summary>
    /// A call whose string argument names an API type, such as <c>game:GetService("Players")</c> or
    /// <c>Instance.new("Part")</c>: the editor offers the names and the call returns that type.
    /// </summary>
    public sealed class CodeApiStringArgumentRule
    {
        public CodeApiStringArgumentRule(string ownerType, string member, bool staticOwner,
            Func<CodeApiType, bool> accepts, CodeCompletionKind kind = CodeCompletionKind.Class,
            bool returnsNamedType = true, Func<CodeApiType, bool> available = null, bool checksArgument = false)
        {
            ChecksArgument = checksArgument;
            OwnerType = ownerType ?? throw new ArgumentNullException(paramName: nameof(ownerType));
            Member = member ?? throw new ArgumentNullException(paramName: nameof(member));
            StaticOwner = staticOwner;
            Accepts = accepts ?? throw new ArgumentNullException(paramName: nameof(accepts));
            Kind = kind;
            ReturnsNamedType = returnsNamedType;
            Available = available ?? (type => !type.IsUnavailable);
        }

        /// <summary>True when the static API check reports an unknown or unavailable name in this argument.</summary>
        public bool ChecksArgument { get; }

        /// <summary>True when the call returns an object of the named type (<c>GetService</c>), false for <c>IsA</c>.</summary>
        public bool ReturnsNamedType { get; }

        /// <summary>Whether a valid argument works on this platform; false dims it as a loud stub.</summary>
        public Func<CodeApiType, bool> Available { get; }

        /// <summary>The receiver type (or a base of it) the method is called on, or the static table's type.</summary>
        public string OwnerType { get; }

        public string Member { get; }

        /// <summary>True for <c>Table.member(...)</c>, false for <c>value:member(...)</c>.</summary>
        public bool StaticOwner { get; }

        /// <summary>Which catalog types are valid arguments.</summary>
        public Func<CodeApiType, bool> Accepts { get; }

        public CodeCompletionKind Kind { get; }
    }

    /// <summary>
    /// Language-neutral API data the editor completes against: types with members, globals, enums and string
    /// argument rules. A host builds it from its own reference data; nothing here is fixed to one engine.
    /// </summary>
    public sealed class CodeApiCatalog
    {
        private readonly Dictionary<string, CodeApiType> _types = new(comparer: StringComparer.Ordinal);
        private readonly Dictionary<string, CodeApiGlobal> _globals = new(comparer: StringComparer.Ordinal);
        private readonly List<CodeApiStringArgumentRule> _rules = new();

        private readonly Dictionary<string, IReadOnlyList<CodeApiMember>> _resolved =
            new(comparer: StringComparer.Ordinal);

        private readonly Dictionary<string, IReadOnlyList<string>> _enumItems = new(comparer: StringComparer.Ordinal);
        private Func<IReadOnlyList<string>> _enumNames;
        private Func<string, IReadOnlyList<string>> _enumItemSource;
        private IReadOnlyList<string> _enumNameList;
        private HashSet<string> _enumNameSet;

        /// <summary>The type of an event member's value (whose methods are Connect, Once, Wait).</summary>
        public string SignalTypeName { get; set; } = "RBXScriptSignal";

        /// <summary>Datatype whose members an enum offers after <c>:</c>.</summary>
        public string EnumTypeName { get; set; } = "Enum";

        /// <summary>Datatype whose members an enum item offers after <c>.</c>.</summary>
        public string EnumItemTypeName { get; set; } = "EnumItem";

        /// <summary>The type an unknown field of a class instance resolves to (a child); null turns child lookup off.</summary>
        public string ChildTypeName { get; set; } = "Instance";

        /// <summary>A type whose unknown fields name services (<c>game.Players</c>); null turns this off.</summary>
        public string ServiceContainerTypeName { get; set; } = "ServiceProvider";

        /// <summary>Methods that return their receiver's own type (<c>part:Clone()</c> is a Part).</summary>
        public HashSet<string> ReceiverTypedMethods { get; } = new(comparer: StringComparer.Ordinal);

        /// <summary>Grows on every change, so editors drop rows they built from an older state of the catalog.</summary>
        public int Version { get; private set; }

        public IReadOnlyCollection<CodeApiGlobal> Globals => _globals.Values;
        public IReadOnlyCollection<CodeApiType> Types => _types.Values;
        public IReadOnlyList<CodeApiStringArgumentRule> StringArgumentRules => _rules;

        public void AddType(CodeApiType type)
        {
            if (type == null) throw new ArgumentNullException(paramName: nameof(type));
            _types[key: type.Name] = type;
            _resolved.Clear();
            Version++;
        }

        public void AddGlobal(CodeApiGlobal global)
        {
            if (global == null) throw new ArgumentNullException(paramName: nameof(global));
            _globals[key: global.Name] = global;
            Version++;
        }

        public void AddStringArgumentRule(CodeApiStringArgumentRule rule)
        {
            _rules.Add(item: rule ?? throw new ArgumentNullException(paramName: nameof(rule)));
            Version++;
        }

        /// <summary>Enum names and items, read lazily on the first <c>Enum.</c> completion.</summary>
        public void SetEnums(Func<IReadOnlyList<string>> names, Func<string, IReadOnlyList<string>> items)
        {
            _enumNames = names;
            _enumItemSource = items;
            _enumNameList = null;
            _enumNameSet = null;
            _enumItems.Clear();
            Version++;
        }

        public bool TryGetType(string name, out CodeApiType type)
        {
            return _types.TryGetValue(key: name ?? "", value: out type);
        }

        public bool TryGetGlobal(string name, out CodeApiGlobal global)
        {
            return _globals.TryGetValue(key: name ?? "", value: out global);
        }

        public IReadOnlyList<string> EnumNames =>
            _enumNameList ??= _enumNames?.Invoke() ?? Array.Empty<string>();

        public bool HasEnum(string name)
        {
            if (name == null) return false;
            _enumNameSet ??= new HashSet<string>(collection: EnumNames, comparer: StringComparer.Ordinal);
            return _enumNameSet.Contains(item: name);
        }

        public IReadOnlyList<string> GetEnumItems(string enumName)
        {
            if (!HasEnum(name: enumName)) return Array.Empty<string>();
            if (_enumItems.TryGetValue(key: enumName, value: out IReadOnlyList<string> items)) return items;
            items = _enumItemSource?.Invoke(arg: enumName) ?? Array.Empty<string>();
            _enumItems[key: enumName] = items;
            return items;
        }

        /// <summary>True when <paramref name="type"/> is <paramref name="ancestor"/> or inherits it.</summary>
        public bool IsA(string type, string ancestor)
        {
            for (int depth = 0; type != null && depth < 64; depth++)
            {
                if (string.Equals(a: type, b: ancestor, comparisonType: StringComparison.Ordinal)) return true;
                type = _types.TryGetValue(key: type, value: out CodeApiType current) ? current.BaseName : null;
            }

            return false;
        }

        /// <summary>Static or instance members of <paramref name="typeName"/> and its bases; nearest declaration wins.</summary>
        public IReadOnlyList<CodeApiMember> GetMembers(string typeName, bool isStatic)
        {
            if (typeName == null) return Array.Empty<CodeApiMember>();
            string key = (isStatic ? "S:" : "I:") + typeName;
            if (_resolved.TryGetValue(key: key, value: out IReadOnlyList<CodeApiMember> cached)) return cached;
            List<CodeApiMember> members = new();
            HashSet<string> seen = new(comparer: StringComparer.Ordinal);
            string current = typeName;
            for (int depth = 0; current != null && depth < 64; depth++)
            {
                if (!_types.TryGetValue(key: current, value: out CodeApiType type)) break;
                foreach (CodeApiMember member in type.DeclaredMembers)
                    if (member.IsStatic == isStatic && seen.Add(item: member.Name))
                        members.Add(item: member);
                // WHY: a table's static members are its own; instances inherit through the class chain only.
                current = isStatic ? null : type.BaseName;
            }

            _resolved[key: key] = members;
            return members;
        }

        /// <summary>Every member named <paramref name="name"/> (overloads keep their order).</summary>
        public List<CodeApiMember> FindMembers(string typeName, string name, bool isStatic)
        {
            List<CodeApiMember> found = new();
            List<CodeApiMember> named = FindDeclaration(typeName: typeName, name: name, isStatic: isStatic,
                firstIndex: out int firstIndex);
            if (named == null) return found;

            for (int index = firstIndex; index < named.Count; index++)
            {
                CodeApiMember member = named[index: index];
                if (member.IsStatic == isStatic) found.Add(item: member);
            }

            return found;
        }

        internal CodeApiMember FindFirstMember(string typeName, string name, bool isStatic)
        {
            List<CodeApiMember> named = FindDeclaration(typeName: typeName, name: name, isStatic: isStatic,
                firstIndex: out int firstIndex);
            return named == null ? null : named[index: firstIndex];
        }

        private List<CodeApiMember> FindDeclaration(string typeName, string name, bool isStatic, out int firstIndex)
        {
            string current = typeName;
            for (int depth = 0; current != null && depth < 64; depth++)
            {
                if (!_types.TryGetValue(key: current, value: out CodeApiType type)) break;
                List<CodeApiMember> named = type.DeclaredNamed(name: name);
                if (named != null)
                    for (int index = 0; index < named.Count; index++)
                        if (named[index: index].IsStatic == isStatic)
                        {
                            firstIndex = index;
                            return named;
                        }

                current = isStatic ? null : type.BaseName;
            }

            firstIndex = -1;
            return null;
        }
    }
}
