using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace RPS
{
    public class MetadataTemplate
    {
        public string template { get; set; }
        public Dictionary<string, string> metadata;
        private Dictionary<string, string> _normalizedMetadata;

        public MetadataTemplate(string metadata) : this(metadata, "") { }

        public MetadataTemplate(string metadata, string template)
        {
            this.template = template;
            parseMetadata(metadata);
        }

        private static string NormalizeKey(string rawKey)
        {
            if (string.IsNullOrEmpty(rawKey)) return string.Empty;
            var sb = new StringBuilder(rawKey.Length);
            foreach (char c in rawKey)
            {
                if (char.IsLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        public void parseMetadata(string metaString)
        {
            metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _normalizedMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (metaString != null)
            {
                foreach (string s in metaString.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] kv = s.Split('\t');
                    if (kv.Length == 2)
                    {
                        string key = kv[0].Trim().ToLowerInvariant();
                        string val = kv[1].Trim();
                        while (metadata.ContainsKey(key))
                        {
                            key += "#";
                        }
                        metadata[key] = val;

                        string norm = NormalizeKey(kv[0]);
                        if (norm.Length > 0 && !_normalizedMetadata.ContainsKey(norm))
                        {
                            _normalizedMetadata[norm] = val;
                        }
                    }
                }
            }

            // Map MetadataExtractor tag names to common ExifTool-style template placeholders
            RegisterAlias("iso", "isospeedratings", "isospeed", "photographicsensitivity");
            RegisterAlias("fnumber", "aperturevalue", "aperture");
            RegisterAlias("exposuretime", "shutterspeedvalue", "shutterspeed");
            RegisterAlias("focallength", "focallengthin35mmformat");
            RegisterAlias("datetimeoriginal", "datecreated", "createdate");
        }

        private void RegisterAlias(string target, params string[] sources)
        {
            if (_normalizedMetadata.ContainsKey(target)) return;
            foreach (string src in sources)
            {
                if (_normalizedMetadata.TryGetValue(src, out string val) && !string.IsNullOrWhiteSpace(val))
                {
                    _normalizedMetadata[target] = val;
                    return;
                }
            }
        }

        public Dictionary<string, string> filter(string keyFilter) => new Dictionary<string, string>();

        public string getAsString()
        {
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, string> entry in metadata)
            {
                sb.Append(entry.Key).Append('\t').AppendLine(entry.Value);
            }
            return sb.ToString();
        }

        public string fillTemplate() => fillTemplate(null);

        public string fillTemplate(string template)
        {
            if (template != null) this.template = template;
            if (string.IsNullOrEmpty(this.template) || metadata.Count == 0)
                return string.Empty;

            var output = new StringBuilder();
            int pos = 0;
            var rxGroups = new Regex("<#[^#]*#>", RegexOptions.Compiled);
            var rxTags = new Regex("{[^}]*}", RegexOptions.Compiled);

            foreach (Match groupMatch in rxGroups.Matches(this.template))
            {
                var tagCode = new StringBuilder();
                string metaKey = "";

                output.Append(this.template, pos, groupMatch.Index - pos);

                int tagPos = 2;
                foreach (Match tagMatch in rxTags.Matches(groupMatch.Value))
                {
                    tagCode.Append(groupMatch.Value, tagPos, tagMatch.Index - tagPos);
                    metaKey = tagMatch.Value.ToLowerInvariant();
                    tagCode.Append(metaKey);
                    metaKey = metaKey.Trim('{', '}');
                    tagPos = tagMatch.Index + tagMatch.Length;
                }
                tagCode.Append(groupMatch.Value, tagPos, groupMatch.Value.Length - tagPos - 2);

                string normKey = NormalizeKey(metaKey);
                if (metadata.TryGetValue(metaKey, out string val) ||
                    _normalizedMetadata.TryGetValue(normKey, out val))
                {
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        output.Append(tagCode.ToString().Replace("{" + metaKey + "}", val));
                    }
                }
                pos = groupMatch.Index + groupMatch.Length;
            }
            output.Append(this.template, pos, this.template.Length - pos);

            // Clean up any trailing separator (e.g. "1/250 sec | f/2.8 | " if FocalLength was absent)
            return Regex.Replace(output.ToString(), @"\s*\|\s*$", string.Empty).Trim();
        }
    }
}
