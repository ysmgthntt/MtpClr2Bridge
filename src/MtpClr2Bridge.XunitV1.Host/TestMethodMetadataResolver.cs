using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.Testing.Platform.Extensions.Messages;

namespace MtpClr2Bridge.XunitV1.Host;

/// <summary>
/// Holds decoded ECMA-335 method identifier metadata and optional source file location for a test method.
/// </summary>
internal sealed class ResolvedTestMethodMetadata
{
    public ResolvedTestMethodMetadata(
        string @namespace,
        string typeName,
        string methodName,
        int methodArity,
        string[] parameterTypeFullNames,
        string returnTypeFullName,
        TestFileLocationProperty? fileLocation)
    {
        Namespace = @namespace;
        TypeName = typeName;
        MethodName = methodName;
        MethodArity = methodArity;
        ParameterTypeFullNames = parameterTypeFullNames;
        ReturnTypeFullName = returnTypeFullName;
        FileLocation = fileLocation;
    }

    public string Namespace { get; }

    public string TypeName { get; }

    public string MethodName { get; }

    public int MethodArity { get; }

    public string[] ParameterTypeFullNames { get; }

    public string ReturnTypeFullName { get; }

    public TestFileLocationProperty? FileLocation { get; }
}

/// <summary>
/// Resolves test method signatures and PDB source locations directly from PE/PDB files without loading the assembly into the CLR.
/// </summary>
internal sealed class TestMethodMetadataResolver
{
    private static readonly byte[] PortablePdbSignature = [(byte)'B', (byte)'S', (byte)'J', (byte)'B'];
    private static readonly byte[] WindowsPdbSignature = Encoding.ASCII.GetBytes("Microsoft C/C++ MSF 7.00");

    private readonly Dictionary<(string FullTypeName, string MethodName), ResolvedTestMethodMetadata> _methods;

    private TestMethodMetadataResolver(Dictionary<(string FullTypeName, string MethodName), ResolvedTestMethodMetadata> methods)
    {
        _methods = methods;
    }

    public static TestMethodMetadataResolver Empty { get; } =
        new TestMethodMetadataResolver(new Dictionary<(string FullTypeName, string MethodName), ResolvedTestMethodMetadata>());

    public static TestMethodMetadataResolver Create(string assemblyPath)
    {
        try
        {
            byte[]? peBytes = TryReadAllBytesShared(assemblyPath);
            if (peBytes == null || peBytes.Length == 0)
            {
                return Empty;
            }

            using MemoryStream peStream = new MemoryStream(peBytes, writable: false);
            using PEReader peReader = new PEReader(peStream, PEStreamOptions.LeaveOpen);
            if (!peReader.HasMetadata)
            {
                return Empty;
            }

            MetadataReader metadataReader = peReader.GetMetadataReader();

            // Index declared methods per TypeDefinitionHandle, resolving overloads deterministically.
            Dictionary<TypeDefinitionHandle, Dictionary<string, MethodDefinitionHandle>> declaredMethodsByType =
                new Dictionary<TypeDefinitionHandle, Dictionary<string, MethodDefinitionHandle>>();
            Dictionary<TypeDefinitionHandle, (string FullName, string Namespace, string TypeName)> typeNames =
                new Dictionary<TypeDefinitionHandle, (string FullName, string Namespace, string TypeName)>();

            foreach (TypeDefinitionHandle typeHandle in metadataReader.TypeDefinitions)
            {
                TypeDefinition typeDef = metadataReader.GetTypeDefinition(typeHandle);
                string simpleName = metadataReader.GetString(typeDef.Name);
                if (string.Equals(simpleName, "<Module>", StringComparison.Ordinal))
                {
                    continue;
                }

                (string fullName, string ns, string typeName) = GetTypeNameParts(metadataReader, typeHandle);
                typeNames[typeHandle] = (fullName, ns, typeName);
                declaredMethodsByType[typeHandle] = CollectDeclaredMethods(metadataReader, typeDef);
            }

            // Build effective (FullTypeName, MethodName) -> MethodDefinitionHandle map including same-assembly inheritance.
            List<(string FullTypeName, string Namespace, string TypeName, string MethodName, MethodDefinitionHandle Handle)> entries =
                new List<(string FullTypeName, string Namespace, string TypeName, string MethodName, MethodDefinitionHandle Handle)>();
            HashSet<MethodDefinitionHandle> referencedHandles = new HashSet<MethodDefinitionHandle>();

            foreach (KeyValuePair<TypeDefinitionHandle, (string FullName, string Namespace, string TypeName)> pair in typeNames)
            {
                TypeDefinitionHandle currentType = pair.Key;
                (string fullName, string ns, string typeName) = pair.Value;

                HashSet<string> seenMethodNames = new HashSet<string>(StringComparer.Ordinal);
                HashSet<TypeDefinitionHandle> visitedTypes = new HashSet<TypeDefinitionHandle>();

                while (!currentType.IsNil && visitedTypes.Add(currentType))
                {
                    if (declaredMethodsByType.TryGetValue(currentType, out Dictionary<string, MethodDefinitionHandle>? methods))
                    {
                        foreach (KeyValuePair<string, MethodDefinitionHandle> methodPair in methods)
                        {
                            if (seenMethodNames.Add(methodPair.Key))
                            {
                                entries.Add((fullName, ns, typeName, methodPair.Key, methodPair.Value));
                                referencedHandles.Add(methodPair.Value);
                            }
                        }
                    }

                    TypeDefinition currentDef = metadataReader.GetTypeDefinition(currentType);
                    currentType = currentDef.BaseType.Kind == HandleKind.TypeDefinition
                        ? (TypeDefinitionHandle)currentDef.BaseType
                        : default;
                }
            }

            Dictionary<MethodDefinitionHandle, TestFileLocationProperty> locations =
                TryReadPdbLocations(peReader, assemblyPath, referencedHandles);

            MetadataTypeNameProvider typeNameProvider = new MetadataTypeNameProvider();
            Dictionary<MethodDefinitionHandle, (string MethodName, int Arity, string[] Parameters, string ReturnType)> decodedSignatures =
                new Dictionary<MethodDefinitionHandle, (string MethodName, int Arity, string[] Parameters, string ReturnType)>();

            foreach (MethodDefinitionHandle methodHandle in referencedHandles)
            {
                try
                {
                    MethodDefinition methodDef = metadataReader.GetMethodDefinition(methodHandle);
                    int arity = methodDef.GetGenericParameters().Count;
                    string rawName = metadataReader.GetString(methodDef.Name);
                    string methodName = StripBacktickArity(rawName, arity);
                    MethodSignature<string> signature = methodDef.DecodeSignature(typeNameProvider, genericContext: null);
                    string[] parameters = signature.ParameterTypes.Length == 0
                        ? Array.Empty<string>()
                        : signature.ParameterTypes.ToArray();
                    decodedSignatures[methodHandle] = (methodName, arity, parameters, signature.ReturnType);
                }
                catch
                {
                    // Skip methods whose signatures cannot be decoded.
                }
            }

            Dictionary<(string FullTypeName, string MethodName), ResolvedTestMethodMetadata> resolved =
                new Dictionary<(string FullTypeName, string MethodName), ResolvedTestMethodMetadata>(entries.Count);

            foreach ((string fullTypeName, string ns, string typeName, string rawMethodName, MethodDefinitionHandle handle) in entries)
            {
                if (!decodedSignatures.TryGetValue(handle, out (string MethodName, int Arity, string[] Parameters, string ReturnType) sig))
                {
                    continue;
                }

                locations.TryGetValue(handle, out TestFileLocationProperty? location);
                resolved[(fullTypeName, rawMethodName)] = new ResolvedTestMethodMetadata(
                    ns,
                    typeName,
                    sig.MethodName,
                    sig.Arity,
                    sig.Parameters,
                    sig.ReturnType,
                    location);
            }

            return new TestMethodMetadataResolver(resolved);
        }
        catch
        {
            return Empty;
        }

        static Dictionary<string, MethodDefinitionHandle> CollectDeclaredMethods(MetadataReader reader, TypeDefinition typeDef)
        {
            Dictionary<string, (MethodDefinitionHandle Handle, bool HasFact)> selected =
                new Dictionary<string, (MethodDefinitionHandle Handle, bool HasFact)>(StringComparer.Ordinal);

            foreach (MethodDefinitionHandle methodHandle in typeDef.GetMethods())
            {
                MethodDefinition methodDef = reader.GetMethodDefinition(methodHandle);
                string methodName = reader.GetString(methodDef.Name);
                if (string.Equals(methodName, ".ctor", StringComparison.Ordinal)
                    || string.Equals(methodName, ".cctor", StringComparison.Ordinal))
                {
                    continue;
                }

                bool hasFact = HasFactDerivedAttribute(reader, methodDef);
                if (!selected.TryGetValue(methodName, out (MethodDefinitionHandle Handle, bool HasFact) existing))
                {
                    selected[methodName] = (methodHandle, hasFact);
                }
                else if (!existing.HasFact && hasFact)
                {
                    selected[methodName] = (methodHandle, true);
                }
            }

            Dictionary<string, MethodDefinitionHandle> result =
                new Dictionary<string, MethodDefinitionHandle>(selected.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, (MethodDefinitionHandle Handle, bool HasFact)> pair in selected)
            {
                result[pair.Key] = pair.Value.Handle;
            }

            return result;
        }

        static bool HasFactDerivedAttribute(MetadataReader reader, MethodDefinition methodDef)
        {
            foreach (CustomAttributeHandle attrHandle in methodDef.GetCustomAttributes())
            {
                CustomAttribute attr = reader.GetCustomAttribute(attrHandle);
                EntityHandle attrTypeHandle = default;

                if (attr.Constructor.Kind == HandleKind.MemberReference)
                {
                    attrTypeHandle = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
                }
                else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
                {
                    attrTypeHandle = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor).GetDeclaringType();
                }

                if (IsFactAttributeType(reader, attrTypeHandle))
                {
                    return true;
                }
            }

            return false;
        }

        static bool IsFactAttributeType(MetadataReader reader, EntityHandle typeHandle)
        {
            HashSet<TypeDefinitionHandle> visited = new HashSet<TypeDefinitionHandle>();
            EntityHandle current = typeHandle;

            while (!current.IsNil)
            {
                if (current.Kind == HandleKind.TypeReference)
                {
                    TypeReference typeRef = reader.GetTypeReference((TypeReferenceHandle)current);
                    string name = reader.GetString(typeRef.Name);
                    return IsFactAttributeName(name);
                }

                if (current.Kind == HandleKind.TypeDefinition)
                {
                    TypeDefinitionHandle defHandle = (TypeDefinitionHandle)current;
                    if (!visited.Add(defHandle))
                    {
                        return false;
                    }

                    TypeDefinition typeDef = reader.GetTypeDefinition(defHandle);
                    string name = reader.GetString(typeDef.Name);
                    if (IsFactAttributeName(name))
                    {
                        return true;
                    }

                    current = typeDef.BaseType;
                    continue;
                }

                return false;
            }

            return false;
        }

        static bool IsFactAttributeName(string name)
        {
            return name.EndsWith("FactAttribute", StringComparison.Ordinal)
                || name.EndsWith("TheoryAttribute", StringComparison.Ordinal);
        }

        static string StripBacktickArity(string name, int arity)
        {
            if (arity <= 0)
            {
                return name;
            }

            string suffix = "`" + arity;
            return name.EndsWith(suffix, StringComparison.Ordinal)
                ? name.Substring(0, name.Length - suffix.Length)
                : name;
        }

        static Dictionary<MethodDefinitionHandle, TestFileLocationProperty> TryReadPdbLocations(
            PEReader peReader,
            string assemblyPath,
            HashSet<MethodDefinitionHandle> methodHandles)
        {
            if (methodHandles.Count == 0)
            {
                return new Dictionary<MethodDefinitionHandle, TestFileLocationProperty>();
            }

            try
            {
                ImmutableArray<DebugDirectoryEntry> debugEntries = peReader.ReadDebugDirectory();

                // 1. Embedded Portable PDB
                foreach (DebugDirectoryEntry entry in debugEntries)
                {
                    if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
                    {
                        using MetadataReaderProvider embeddedProvider = peReader.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
                        return ReadPortablePdbLocations(embeddedProvider.GetMetadataReader(), methodHandles);
                    }
                }

                // 2. External PDB candidates (side-by-side first, then CodeView path)
                List<string> candidatePaths = new List<string>();
                HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                string sideBySidePdb = Path.ChangeExtension(assemblyPath, ".pdb");
                if (!string.IsNullOrEmpty(sideBySidePdb) && seenPaths.Add(sideBySidePdb))
                {
                    candidatePaths.Add(sideBySidePdb);
                }

                string assemblyDir = Path.GetDirectoryName(assemblyPath) ?? string.Empty;
                foreach (DebugDirectoryEntry entry in debugEntries)
                {
                    if (entry.Type != DebugDirectoryEntryType.CodeView)
                    {
                        continue;
                    }

                    try
                    {
                        CodeViewDebugDirectoryData codeView = peReader.ReadCodeViewDebugDirectoryData(entry);
                        if (string.IsNullOrEmpty(codeView.Path))
                        {
                            continue;
                        }

                        string resolvedPath = Path.IsPathRooted(codeView.Path)
                            ? codeView.Path
                            : Path.GetFullPath(Path.Combine(assemblyDir, codeView.Path));
                        if (seenPaths.Add(resolvedPath))
                        {
                            candidatePaths.Add(resolvedPath);
                        }
                    }
                    catch
                    {
                        // Ignore malformed CodeView entries.
                    }
                }

                string? windowsPdbPath = null;
                foreach (string candidatePath in candidatePaths)
                {
                    byte[]? pdbBytes = TryReadAllBytesShared(candidatePath);
                    if (pdbBytes == null || pdbBytes.Length < 4)
                    {
                        continue;
                    }

                    if (StartsWithSignature(pdbBytes, PortablePdbSignature))
                    {
                        using MemoryStream pdbStream = new MemoryStream(pdbBytes, writable: false);
                        using MetadataReaderProvider pdbProvider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
                        return ReadPortablePdbLocations(pdbProvider.GetMetadataReader(), methodHandles);
                    }

                    if (windowsPdbPath == null && StartsWithSignature(pdbBytes, WindowsPdbSignature))
                    {
                        windowsPdbPath = candidatePath;
                    }
                }

                // 3. Windows PDB fallback via diasymreader COM interop
                if (windowsPdbPath != null)
                {
                    return WindowsPdbReader.ReadLocations(assemblyPath, windowsPdbPath, methodHandles);
                }
            }
            catch
            {
                // Fault-tolerant: omit locations if the PDB is missing or unreadable.
            }

            return new Dictionary<MethodDefinitionHandle, TestFileLocationProperty>();
        }

        static Dictionary<MethodDefinitionHandle, TestFileLocationProperty> ReadPortablePdbLocations(
            MetadataReader pdbReader,
            HashSet<MethodDefinitionHandle> methodHandles)
        {
            Dictionary<MethodDefinitionHandle, TestFileLocationProperty> locations =
                new Dictionary<MethodDefinitionHandle, TestFileLocationProperty>();

            foreach (MethodDefinitionHandle methodHandle in methodHandles)
            {
                try
                {
                    MethodDebugInformation debugInfo = pdbReader.GetMethodDebugInformation(methodHandle);
                    if (debugInfo.SequencePointsBlob.IsNil)
                    {
                        continue;
                    }

                    string? filePath = null;
                    int startLine = 0;
                    int startColumn = 0;
                    int endLine = 0;
                    int endColumn = 0;
                    bool found = false;

                    foreach (SequencePoint sp in debugInfo.GetSequencePoints())
                    {
                        if (sp.IsHidden)
                        {
                            continue;
                        }

                        if (!found)
                        {
                            if (sp.Document.IsNil)
                            {
                                continue;
                            }

                            Document doc = pdbReader.GetDocument(sp.Document);
                            if (doc.Name.IsNil)
                            {
                                continue;
                            }

                            string docPath = pdbReader.GetString(doc.Name);
                            if (string.IsNullOrEmpty(docPath))
                            {
                                continue;
                            }

                            filePath = docPath;
                            startLine = sp.StartLine;
                            startColumn = sp.StartColumn;
                            found = true;
                        }

                        endLine = sp.EndLine;
                        endColumn = sp.EndColumn;
                    }

                    if (found && filePath != null)
                    {
                        locations[methodHandle] = new TestFileLocationProperty(
                            filePath,
                            new LinePositionSpan(
                                new LinePosition(startLine, startColumn),
                                new LinePosition(endLine, endColumn)));
                    }
                }
                catch
                {
                    // Skip methods whose debug info cannot be read.
                }
            }

            return locations;
        }

        static byte[]? TryReadAllBytesShared(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                using FileStream stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using MemoryStream memory = new MemoryStream();
                stream.CopyTo(memory);
                return memory.ToArray();
            }
            catch
            {
                return null;
            }
        }

        static bool StartsWithSignature(byte[] data, byte[] signature)
        {
            if (data.Length < signature.Length)
            {
                return false;
            }

            for (int i = 0; i < signature.Length; i++)
            {
                if (data[i] != signature[i])
                {
                    return false;
                }
            }

            return true;
        }
    }

    public bool TryResolve(string fullTypeName, string methodName, out ResolvedTestMethodMetadata? metadata)
    {
        return _methods.TryGetValue((fullTypeName, methodName), out metadata);
    }

    private static (string FullName, string Namespace, string TypeName) GetTypeNameParts(
        MetadataReader reader,
        TypeDefinitionHandle handle)
    {
        TypeDefinition typeDef = reader.GetTypeDefinition(handle);
        string name = reader.GetString(typeDef.Name);
        TypeDefinitionHandle declaringType = typeDef.GetDeclaringType();

        if (!declaringType.IsNil)
        {
            (string declaringFull, string declaringNs, string declaringTypeName) = GetTypeNameParts(reader, declaringType);
            return (declaringFull + "+" + name, declaringNs, declaringTypeName + "+" + name);
        }

        string ns = reader.GetString(typeDef.Namespace);
        string fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        return (fullName, ns, name);
    }

    private sealed class MetadataTypeNameProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
        {
            PrimitiveTypeCode.Void => "System.Void",
            PrimitiveTypeCode.Boolean => "System.Boolean",
            PrimitiveTypeCode.Char => "System.Char",
            PrimitiveTypeCode.SByte => "System.SByte",
            PrimitiveTypeCode.Byte => "System.Byte",
            PrimitiveTypeCode.Int16 => "System.Int16",
            PrimitiveTypeCode.UInt16 => "System.UInt16",
            PrimitiveTypeCode.Int32 => "System.Int32",
            PrimitiveTypeCode.UInt32 => "System.UInt32",
            PrimitiveTypeCode.Int64 => "System.Int64",
            PrimitiveTypeCode.UInt64 => "System.UInt64",
            PrimitiveTypeCode.Single => "System.Single",
            PrimitiveTypeCode.Double => "System.Double",
            PrimitiveTypeCode.String => "System.String",
            PrimitiveTypeCode.TypedReference => "System.TypedReference",
            PrimitiveTypeCode.IntPtr => "System.IntPtr",
            PrimitiveTypeCode.UIntPtr => "System.UIntPtr",
            PrimitiveTypeCode.Object => "System.Object",
            _ => typeCode.ToString(),
        };

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            return GetTypeNameParts(reader, handle).FullName;
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            return GetFullTypeReferenceName(reader, handle);

            static string GetFullTypeReferenceName(MetadataReader metadataReader, TypeReferenceHandle typeRefHandle)
            {
                TypeReference typeRef = metadataReader.GetTypeReference(typeRefHandle);
                string name = metadataReader.GetString(typeRef.Name);
                if (typeRef.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    return GetFullTypeReferenceName(metadataReader, (TypeReferenceHandle)typeRef.ResolutionScope) + "+" + name;
                }

                string ns = metadataReader.GetString(typeRef.Namespace);
                return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            }
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        }

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape)
        {
            if (shape.Rank <= 1)
            {
                return elementType + "[*]";
            }

            return elementType + "[" + new string(',', shape.Rank - 1) + "]";
        }

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            return genericType + "<" + string.Join(",", typeArguments) + ">";
        }

        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;

        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

        public string GetPinnedType(string elementType) => elementType;

        public string GetFunctionPointerType(MethodSignature<string> signature) => "System.IntPtr";
    }
}
