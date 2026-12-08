using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Linq.JsonPath;

namespace ModTek.Features.AdvJSONMerge;

internal class Instruction
{
    [JsonProperty(Required = Required.Always)]
    [JsonConverter(typeof(StringEnumConverter))]
    internal MergeAction Action;

    [JsonProperty(Required = Required.Always)]
    public string JSONPath;

    [JsonProperty]
    public JToken Value;

    [JsonProperty]
    public bool AutoCreateProperty;

    public void Process(JObject root)
    {
        var jTokens = GetOrCreateJTokens(root);
        if (jTokens.Count == 0)
        {
            throw new Exception("Did not find anything");
        }

        foreach (var jToken in jTokens)
        {
            switch (Action)
            {
                case MergeAction.Remove:
                {
                    if (jToken.Parent is JProperty)
                    {
                        jToken.Parent.Remove();
                    }
                    else
                    {
                        jToken.Remove();
                    }

                    break;
                }
                case MergeAction.Replace:
                {
                    jToken.Replace(Value);
                    break;
                }
                case MergeAction.ArrayAdd:
                {
                    if (jToken is not JArray jArray)
                    {
                        throw new Exception("JSONPath needs to point to an array");
                    }

                    jArray.Add(Value);
                    break;
                }
                case MergeAction.ArrayAddAfter:
                {
                    jToken.AddAfterSelf(Value);
                    break;
                }
                case MergeAction.ArrayAddBefore:
                {
                    jToken.AddBeforeSelf(Value);
                    break;
                }
                case MergeAction.ObjectMerge:
                {
                    if (jToken is not JObject jObject1 || Value is not JObject jObject2)
                    {
                        throw new Exception("JSONPath has to point to an object and Value has to be an object");
                    }

                    // same behavior as partial json merging
                    jObject1.Merge(jObject2, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                    break;
                }
                case MergeAction.ArrayConcat:
                {
                    if (jToken is not JArray jArray1 || Value is not JArray jArray2)
                    {
                        throw new Exception("JSONPath has to point to an array and Value has to be an array");
                    }

                    jArray1.Merge(jArray2, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Concat });
                    break;
                }
                default:
                {
                    throw new Exception("Unhandled action");
                }
            }
        }
    }

    // Retail BattleTech ships Newtonsoft.Json 10.0.3 while UCU ships 13.0.2, where two JsonPath internals
    // used by AutoCreateProperty changed: FieldFilter.Name became a field (was a property) and
    // PathFilter.ExecuteFilter replaced its bool errorWhenNoMatch parameter with JsonSelectSettings.
    // Bind both once at runtime so one ModTek.dll works against either version without #if splits.
    private static readonly Func<FieldFilter, string> GetFieldFilterName = BindFieldFilterName();
    private static readonly Func<PathFilter, JToken, IEnumerable<JToken>, IEnumerable<JToken>> ExecutePathFilter = BindExecuteFilter();

    private static Func<FieldFilter, string> BindFieldFilterName()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var prop = typeof(FieldFilter).GetProperty("Name", flags);
        if (prop != null)
        {
            return (Func<FieldFilter, string>)Delegate.CreateDelegate(typeof(Func<FieldFilter, string>), prop.GetGetMethod(true));
        }

        var field = typeof(FieldFilter).GetField("Name", flags)
            ?? throw new MissingMemberException(typeof(FieldFilter).FullName, "Name");
        return filter => (string)field.GetValue(filter);
    }

    private static Func<PathFilter, JToken, IEnumerable<JToken>, IEnumerable<JToken>> BindExecuteFilter()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var v10 = typeof(PathFilter).GetMethod("ExecuteFilter", flags, null, new[] { typeof(JToken), typeof(IEnumerable<JToken>), typeof(bool) }, null);
        if (v10 != null)
        {
            var fn = (Func<PathFilter, JToken, IEnumerable<JToken>, bool, IEnumerable<JToken>>)Delegate.CreateDelegate(
                typeof(Func<PathFilter, JToken, IEnumerable<JToken>, bool, IEnumerable<JToken>>), v10
            );
            return (filter, root, current) => fn(filter, root, current, false);
        }

        var v13 = typeof(PathFilter).GetMethods(flags).FirstOrDefault(m =>
            m.Name == "ExecuteFilter" && m.GetParameters().Length == 3
        ) ?? throw new MissingMethodException(typeof(PathFilter).FullName, "ExecuteFilter");
        return (filter, root, current) => (IEnumerable<JToken>)v13.Invoke(filter, new object[] { root, current, null });
    }

    private List<JToken> GetOrCreateJTokens(JToken root)
    {
        if (!AutoCreateProperty)
        {
            return root.SelectTokens(JSONPath).ToList();
        }

        var jPath = new JPath(JSONPath);
        var filterCount = jPath.Filters.Count;
        if (filterCount < 1)
        {
            throw new Exception($"{nameof(AutoCreateProperty)}: JSONPath does not contain a field property expression");
        }

        var lastIndex = filterCount - 1;
        var fieldFilter = jPath.Filters[lastIndex] as FieldFilter;
        var fieldName = fieldFilter != null ? GetFieldFilterName(fieldFilter) : null;
        if (fieldName == null)
        {
            throw new Exception($"{nameof(AutoCreateProperty)}: JSONPath does not contain a field property expression at the end");
        }

        IEnumerable<JToken> tmpTokens = new[]
        {
            root
        };
        for (var index = 0; index < lastIndex; index++)
        {
            var filter = jPath.Filters[index];
            tmpTokens = ExecutePathFilter(filter, root, tmpTokens);
        }

        var defaultValue = GetDefaultValueForAction();

        var tokens = new List<JToken>();
        foreach (var parentToken in tmpTokens)
        {
            var found = ExecutePathFilter(fieldFilter, root, new[] { parentToken }).SingleOrDefault();
            if (found == null)
            {
                if (parentToken is not JObject parentObject)
                {
                    throw new Exception($"{nameof(AutoCreateProperty)}: The container is not an object and does not accept properties");
                }
                var property = new JProperty(fieldName)
                {
                    Value = defaultValue
                };
                parentObject.Add(property);
                tokens.Add(property.Value);
            }
            else
            {
                tokens.Add(found);
            }
        }

        return tokens;
    }

    private JToken GetDefaultValueForAction()
    {
        switch (Action)
        {
            case MergeAction.ArrayAdd:
            case MergeAction.ArrayConcat:
                return new JArray();
            case MergeAction.Replace: // doesn't matter, will be replaced anyway
            case MergeAction.ObjectMerge:
                return new JObject();
            default:
                throw new Exception($"{nameof(AutoCreateProperty)}: The merge action is not supported");
        }
    }
}
