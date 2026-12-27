// Copyright 2026 TXH Cat. Licensed under the Apache License, Version 2.0.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using LuauFlow.Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace LuauFlow.Unity.Core.Editor
{
    public static partial class LuauFlowTools
    {
        private sealed class QueryProfileDeclarations
        {
            internal readonly string Name, Source;
            internal readonly SortedDictionary<string, (LuauFlowQuerySignature Signature, string Source)> Queries =
                new(StringComparer.Ordinal);

            internal QueryProfileDeclarations(string name, string source)
            {
                Name = name;
                Source = source;
            }

            internal void Include(LuauFlowQueryCatalog catalog, string source)
            {
                foreach (var signature in catalog)
                {
                    if (!Queries.TryGetValue(signature.Name, out var previous))
                        Queries.Add(signature.Name, (signature, source));
                    else if (!previous.Signature.Equals(signature))
                        throw new BuildFailedException($"Conflicting query '{signature.Name}' in profile '{Name}'. " +
                            $"{previous.Source} declares {previous.Signature}. {source} declares {signature}.");
                }
            }
        }

        private static string CatalogSource(FieldInfo field) =>
            $"{field.Module.Assembly.GetName().Name}/{field.DeclaringType.FullName}.{field.Name}";

        private static LuauFlowQueryCatalog ReadCatalog(FieldInfo field, string source)
        {
            LuauFlowQueryCatalog catalog;
            try { catalog = (LuauFlowQueryCatalog)field.GetValue(null); }
            catch (Exception error)
            {
                throw new BuildFailedException($"Cannot read query catalog {source}. {error.GetBaseException().Message}");
            }
            return catalog ?? throw new BuildFailedException($"Query catalog {source} is null.");
        }

        private static SortedDictionary<string, LuauFlowQueryCatalog> DiscoverQueryProfiles()
        {
            // Profile names become paths, while LF.query keys remain case-sensitive.
            var groups = new Dictionary<string, QueryProfileDeclarations>(StringComparer.OrdinalIgnoreCase);
            var fields = TypeCache.GetFieldsWithAttribute<LuauFlowQueryCatalogAttribute>();
            foreach (var field in fields.OrderBy(CatalogSource, StringComparer.Ordinal))
            {
                string source = CatalogSource(field);
                if (!field.IsPublic || !field.IsStatic || !field.IsInitOnly ||
                    field.FieldType != typeof(LuauFlowQueryCatalog) || field.DeclaringType.ContainsGenericParameters)
                    throw new BuildFailedException($"Declare {source} as a public static readonly LuauFlowQueryCatalog " +
                        "on a non-generic type.");

                // Read only the marker metadata and its annotated field. No
                // World, provider instance or query callback is needed here.
                LuauFlowQueryCatalog catalog = null;
                foreach (var marker in field.GetCustomAttributesData())
                {
                    if (marker.AttributeType != typeof(LuauFlowQueryCatalogAttribute)) continue;
                    string profile = marker.ConstructorArguments[0].Value as string;
                    if (profile == null || !Regex.IsMatch(profile, @"\A[A-Za-z0-9_-]{1,64}\z") ||
                        Regex.IsMatch(profile, @"\A(con|prn|aux|nul|com\d|lpt\d)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        throw new BuildFailedException($"Invalid query profile '{profile}' on {source}. " +
                            "Use 1 to 64 ASCII letters, digits, underscores or hyphens and avoid reserved device names.");
                    if (!groups.TryGetValue(profile, out var group))
                        groups.Add(profile, group = new QueryProfileDeclarations(profile, source));
                    else if (group.Name != profile)
                        throw new BuildFailedException($"Query profiles '{group.Name}' on {group.Source} and " +
                            $"'{profile}' on {source} differ only in case.");

                    catalog ??= ReadCatalog(field, source);
                    group.Include(catalog, source);
                }
            }
            var result = new SortedDictionary<string, LuauFlowQueryCatalog>(StringComparer.Ordinal);
            foreach (var group in groups.Values)
                result.Add(group.Name, new LuauFlowQueryCatalog(group.Queries.Values.Select(v => v.Signature).ToArray()));
            if (result.Count == 0) result.Add("Default", new LuauFlowQueryCatalog());
            return result;
        }

        [Serializable] private sealed class CatalogData
        {
            public QueryData[] queries;
        }

        [Serializable] private sealed class QueryData
        {
            public string name;
            public string[] args;
            public string result;
            public bool nullable, deterministicAllowed;
        }

        private static string CatalogJson(LuauFlowQueryCatalog catalog)
        {
            var data = new CatalogData { queries = new QueryData[catalog.Count] };
            int index = 0;
            foreach (var signature in catalog.OrderBy(s => s.Name, StringComparer.Ordinal))
            {
                var args = new string[signature.Arguments.Length];
                for (int i = 0; i < args.Length; ++i) args[i] = signature.Arguments[i].ToString();
                data.queries[index++] = new QueryData
                {
                    name = signature.Name, args = args, result = signature.Result.ToString(),
                    nullable = signature.Nullable, deterministicAllowed = signature.DeterministicAllowed
                };
            }
            return JsonUtility.ToJson(data);
        }
    }
}
