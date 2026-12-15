using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Testing.Platform.Extensions.Messages;

namespace MtpClr2Bridge.XunitV1.Host;

/// <summary>
/// Reads source file locations from Windows PDB files via .NET Framework's COM symbol reader without leaving files locked.
/// </summary>
internal static class WindowsPdbReader
{
    private const int HiddenSequencePointLine = 0xFEEFEE;
    private const uint OpenScopeReadOnly = 0x00000010;

    private static readonly Guid ClsidCorMetaDataDispenser = new Guid("E5CB7A31-7512-11D2-89CE-0080C792E5D8");
    private static readonly Guid IidMetaDataImport = new Guid("7DAC8207-D3AE-4C75-9B67-92801A497D44");
    private static readonly Guid ClsidCorSymBinderSxS = new Guid("0A29FF9E-7F9C-4437-8B11-F424491E3931");

    public static Dictionary<MethodDefinitionHandle, TestFileLocationProperty> ReadLocations(
        string assemblyPath,
        string pdbPath,
        IReadOnlyCollection<MethodDefinitionHandle> methodHandles)
    {
        Dictionary<MethodDefinitionHandle, TestFileLocationProperty> locations = new Dictionary<MethodDefinitionHandle, TestFileLocationProperty>();
        if (methodHandles.Count == 0)
        {
            return locations;
        }

        object? dispenserObj = null;
        object? importerObj = null;
        object? binderObj = null;
        ISymUnmanagedReader? reader = null;

        try
        {
            Type? dispenserType = Type.GetTypeFromCLSID(ClsidCorMetaDataDispenser);
            Type? binderType = Type.GetTypeFromCLSID(ClsidCorSymBinderSxS);
            if (dispenserType == null || binderType == null)
            {
                return locations;
            }

            dispenserObj = Activator.CreateInstance(dispenserType);
            if (dispenserObj is not IMetaDataDispenser dispenser)
            {
                return locations;
            }

            Guid importIid = IidMetaDataImport;
            int hr = dispenser.OpenScope(assemblyPath, OpenScopeReadOnly, ref importIid, out importerObj);
            if (hr < 0 || importerObj == null)
            {
                return locations;
            }

            binderObj = Activator.CreateInstance(binderType);
            if (binderObj is not ISymUnmanagedBinder binder)
            {
                return locations;
            }

            string? searchPath = Path.GetDirectoryName(pdbPath);
            hr = binder.GetReaderForFile(importerObj, assemblyPath, searchPath, out reader);
            if (hr < 0 || reader == null)
            {
                return locations;
            }

            foreach (MethodDefinitionHandle methodHandle in methodHandles)
            {
                TestFileLocationProperty? location = TryReadMethodLocation(reader, MetadataTokens.GetToken(methodHandle));
                if (location != null)
                {
                    locations[methodHandle] = location;
                }
            }
        }
        catch
        {
            // Fault-tolerant: omit locations if the Windows PDB cannot be read.
        }
        finally
        {
            if (reader is ISymUnmanagedDispose disposableReader)
            {
                try
                {
                    disposableReader.Destroy();
                }
                catch
                {
                    // Ignore cleanup failures.
                }
            }

            ReleaseComObject(reader);
            ReleaseComObject(binderObj);
            ReleaseComObject(importerObj);
            ReleaseComObject(dispenserObj);
        }

        return locations;

        static TestFileLocationProperty? TryReadMethodLocation(ISymUnmanagedReader symReader, int methodToken)
        {
            ISymUnmanagedMethod? method = null;
            ISymUnmanagedDocument[]? documents = null;
            try
            {
                int hr = symReader.GetMethod(methodToken, out method);
                if (hr < 0 || method == null)
                {
                    return null;
                }

                hr = method.GetSequencePointCount(out int pointCount);
                if (hr < 0 || pointCount <= 0)
                {
                    return null;
                }

                int[] offsets = new int[pointCount];
                documents = new ISymUnmanagedDocument[pointCount];
                int[] lines = new int[pointCount];
                int[] columns = new int[pointCount];
                int[] endLines = new int[pointCount];
                int[] endColumns = new int[pointCount];

                hr = method.GetSequencePoints(
                    pointCount,
                    out int actualCount,
                    offsets,
                    documents,
                    lines,
                    columns,
                    endLines,
                    endColumns);
                if (hr < 0 || actualCount <= 0)
                {
                    return null;
                }

                int count = Math.Min(pointCount, actualCount);
                string? filePath = null;
                int startLine = 0;
                int startColumn = 0;
                int endLine = 0;
                int endColumn = 0;
                bool found = false;

                for (int i = 0; i < count; i++)
                {
                    if (lines[i] == HiddenSequencePointLine || lines[i] <= 0)
                    {
                        continue;
                    }

                    if (!found)
                    {
                        ISymUnmanagedDocument? doc = documents[i];
                        if (doc == null)
                        {
                            continue;
                        }

                        string? url = TryGetDocumentUrl(doc);
                        if (string.IsNullOrEmpty(url))
                        {
                            continue;
                        }

                        filePath = url;
                        startLine = lines[i];
                        startColumn = columns[i];
                        found = true;
                    }

                    endLine = endLines[i] > 0 ? endLines[i] : lines[i];
                    endColumn = endColumns[i];
                }

                if (!found || filePath == null)
                {
                    return null;
                }

                return new TestFileLocationProperty(
                    filePath,
                    new LinePositionSpan(
                        new LinePosition(startLine, startColumn),
                        new LinePosition(endLine, endColumn)));
            }
            catch
            {
                return null;
            }
            finally
            {
                if (documents != null)
                {
                    HashSet<ISymUnmanagedDocument> released = new HashSet<ISymUnmanagedDocument>(ReferenceComparer<ISymUnmanagedDocument>.Instance);
                    for (int i = 0; i < documents.Length; i++)
                    {
                        ISymUnmanagedDocument? doc = documents[i];
                        if (doc != null && released.Add(doc))
                        {
                            ReleaseComObject(doc);
                        }
                    }
                }

                ReleaseComObject(method);
            }
        }

        static string? TryGetDocumentUrl(ISymUnmanagedDocument document)
        {
            int hr = document.GetURL(0, out int urlLength, null);
            if (hr < 0 || urlLength <= 0)
            {
                return null;
            }

            char[] buffer = new char[urlLength];
            hr = document.GetURL(urlLength, out int actualLength, buffer);
            if (hr < 0 || actualLength <= 0)
            {
                return null;
            }

            int length = Math.Min(buffer.Length, actualLength);
            while (length > 0 && buffer[length - 1] == '\0')
            {
                length--;
            }

            return length > 0 ? new string(buffer, 0, length) : null;
        }
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.FinalReleaseComObject(comObject);
            }
            catch
            {
                // Ignore cleanup failures.
            }
        }
    }

    private sealed class ReferenceComparer<T> : IEqualityComparer<T>
        where T : class
    {
        public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }

    [ComImport]
    [Guid("809C652E-7396-11D2-9771-00A0C9B4D50C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMetaDataDispenser
    {
        void DefineScopePlaceholder();

        [PreserveSig]
        int OpenScope(
            [In, MarshalAs(UnmanagedType.LPWStr)] string szScope,
            [In] uint dwOpenFlags,
            [In] ref Guid riid,
            [Out, MarshalAs(UnmanagedType.IUnknown)] out object? ppIUnk);
    }

    [ComImport]
    [Guid("AA544D42-28CB-11D3-BD22-0000F80849BD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISymUnmanagedBinder
    {
        [PreserveSig]
        int GetReaderForFile(
            [In, MarshalAs(UnmanagedType.IUnknown)] object importer,
            [In, MarshalAs(UnmanagedType.LPWStr)] string fileName,
            [In, MarshalAs(UnmanagedType.LPWStr)] string? searchPath,
            [Out, MarshalAs(UnmanagedType.Interface)] out ISymUnmanagedReader? pRetVal);
    }

    [ComImport]
    [Guid("B4CE6286-2A6B-3712-A3B7-1EE1DAD467B5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISymUnmanagedReader
    {
        void GetDocumentPlaceholder();

        void GetDocumentsPlaceholder();

        void GetUserEntryPointPlaceholder();

        [PreserveSig]
        int GetMethod(
            [In] int methodToken,
            [Out, MarshalAs(UnmanagedType.Interface)] out ISymUnmanagedMethod? pRetVal);
    }

    [ComImport]
    [Guid("969708D2-05E5-4861-A3B0-96E473CDF63F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISymUnmanagedDispose
    {
        [PreserveSig]
        int Destroy();
    }

    [ComImport]
    [Guid("B62B923C-B500-3158-A543-24F307A8B7E1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISymUnmanagedMethod
    {
        void GetTokenPlaceholder();

        [PreserveSig]
        int GetSequencePointCount(out int pRetVal);

        void GetRootScopePlaceholder();

        void GetScopeFromOffsetPlaceholder();

        void GetOffsetPlaceholder();

        void GetRangesPlaceholder();

        void GetParametersPlaceholder();

        void GetNamespacePlaceholder();

        void GetSourceStartEndPlaceholder();

        [PreserveSig]
        int GetSequencePoints(
            [In] int cPoints,
            [Out] out int pcPoints,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] int[] offsets,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] ISymUnmanagedDocument[] documents,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] int[] lines,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] int[] columns,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] int[] endLines,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] int[] endColumns);
    }

    [ComImport]
    [Guid("40DE4037-7C81-3E1E-B022-AE1ABFF2CA08")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISymUnmanagedDocument
    {
        [PreserveSig]
        int GetURL(
            [In] int cchUrl,
            [Out] out int pcchUrl,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] char[]? szUrl);
    }
}
