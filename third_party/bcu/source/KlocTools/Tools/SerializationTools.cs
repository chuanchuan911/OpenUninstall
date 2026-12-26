/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): reuse the default XML serializer assembly and remove invalid UTF-16 safely.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

namespace Klocman.Tools
{
    public static class SerializationTools
    {
        public static string SanitizeInvalidXmlCharacters(string input)
        {
            if (string.IsNullOrEmpty(input))
                return input;

            StringBuilder output = null;
            for (var i = 0; i < input.Length; i++)
            {
                if (XmlConvert.IsXmlChar(input[i]))
                    output?.Append(input[i]);
                else if (char.IsSurrogatePair(input, i))
                {
                    output?.Append(input, i, 2);
                    i++;
                }
                else
                {
                    output ??= new StringBuilder(input.Length).Append(input, 0, i);
                }
            }

            return output?.ToString() ?? input;
        }

        public static T DeserializeFromXml<T>(string fullFilename)
        {
            var serializer = new XmlSerializer(typeof(T));
            using (var reader = new StreamReader(fullFilename))
            {
                var deserialized = serializer.Deserialize(reader.BaseStream);
                return (T)deserialized;
            }
        }

        public static void SerializeToXml<T>(string fullFilename, T input, XmlAttributeOverrides attributeOverrides = null)
        {
            // The overrides overload creates a dynamic assembly even when overrides are null.
            var serializer = attributeOverrides == null
                ? new XmlSerializer(typeof(T))
                : new XmlSerializer(typeof(T), attributeOverrides);
            using (var writer = new StreamWriter(fullFilename))
            {
                serializer.Serialize(writer.BaseStream, input);
            }
        }
        
        public static IDictionary<TKey, TValue> DeserializeDictionary<TKey, TValue>(string filename)
        {
            var l = DeserializeFromXml<List<DictSerializeData<TKey, TValue>>>(filename);

            return l.ToDictionary(x => x.Key, x => x.Data);
        }

        public static void SerializeDictionary<TKey, TValue>(IDictionary<TKey, TValue> source, string filename)
        {
            SerializeToXml(filename, source.Select(x => new DictSerializeData<TKey, TValue>(x.Key, x.Value)).ToList());
        }
        
        [Serializable]
        public class DictSerializeData<TKey, TValue>
        {
            public DictSerializeData()
            {
            }

            public DictSerializeData(TKey key, TValue data)
            {
                Key = key;
                Data = data;
            }

            public TValue Data { get; set; }
            public TKey Key { get; set; }
        }

    }
}
