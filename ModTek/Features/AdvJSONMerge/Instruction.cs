using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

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

    private List<JToken> GetOrCreateJTokens(JToken root)
    {
        if (!AutoCreateProperty)
        {
            return root.SelectTokens(JSONPath).ToList();
        }

        if (!TrySplitTrailingField(JSONPath, out var parentPath, out var fieldName))
        {
            throw new Exception($"{nameof(AutoCreateProperty)}: JSONPath does not contain a field property expression at the end");
        }

        var defaultValue = GetDefaultValueForAction();
        var tokens = new List<JToken>();
        foreach (var parentToken in root.SelectTokens(parentPath))
        {
            if (parentToken is not JObject parentObject)
            {
                throw new Exception($"{nameof(AutoCreateProperty)}: The container is not an object and does not accept properties");
            }

            if (parentObject.TryGetValue(fieldName, out var existing))
            {
                tokens.Add(existing);
            }
            else
            {
                var property = new JProperty(fieldName, defaultValue);
                parentObject.Add(property);
                tokens.Add(property.Value);
            }
        }

        return tokens;
    }

    // Splits a trailing simple field selector (`.name`, `['name']`, `["name"]`, or bare `name`)
    // so AutoCreateProperty only relies on public JToken.SelectTokens across Newtonsoft.Json 10 and 13.
    private static bool TrySplitTrailingField(string jsonPath, out string parentPath, out string fieldName)
    {
        parentPath = null;
        fieldName = null;
        var path = jsonPath?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (path[path.Length - 1] == ']')
        {
            var closeQuote = path.Length - 2;
            if (closeQuote < 2 || (path[closeQuote] != '\'' && path[closeQuote] != '"'))
            {
                return false;
            }

            var quote = path[closeQuote];
            var sb = new StringBuilder();
            var i = closeQuote - 1;
            while (i >= 0)
            {
                if (path[i] == quote)
                {
                    if (i > 0 && path[i - 1] == '\\')
                    {
                        sb.Insert(0, quote);
                        i -= 2;
                        continue;
                    }
                    break;
                }
                sb.Insert(0, path[i--]);
            }

            if (i < 1 || path[i - 1] != '[')
            {
                return false;
            }
            var openBracket = i - 1;
            if (openBracket >= 2 && path[openBracket - 1] == '.' && path[openBracket - 2] == '.')
            {
                return false;
            }

            parentPath = openBracket == 0 ? "$" : path.Substring(0, openBracket);
            fieldName = sb.ToString();
            return fieldName.Length > 0;
        }

        var lastDot = path.LastIndexOf('.');
        if (lastDot > 0 && path[lastDot - 1] == '.')
        {
            return false;
        }

        var candidate = lastDot >= 0 ? path.Substring(lastDot + 1) : path;
        if (candidate.Length == 0 || candidate == "$" || candidate == "*" || candidate.IndexOfAny(new[] { '[', ']', '(', ')', '?', '@', ' ', '\t' }) >= 0)
        {
            return false;
        }

        parentPath = lastDot <= 0 ? "$" : path.Substring(0, lastDot);
        fieldName = candidate;
        return true;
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
