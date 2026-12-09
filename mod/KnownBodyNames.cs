using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LocalOuterWildsControl
{
    internal sealed class KnownBodyNames
    {
        private readonly HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
        private const int Limit = 32;

        internal static bool Valid(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length>32) return false;
            foreach (char ch in name)
                if (Char.IsControl(ch) || ch=='<' || ch=='>') return false;
            return true;
        }

        internal static KnownBodyNames Load(string file)
        {
            var catalog=new KnownBodyNames();
            if (File.Exists(file))
                foreach(string line in File.ReadAllLines(file,Encoding.UTF8))
                    if (catalog.names.Count<Limit && Valid(line.Trim()))
                        catalog.names.Add(line.Trim());
            return catalog;
        }

        internal bool Contains(string name) { return Valid(name) && names.Contains(name); }

        internal string[] Names()
        {
            var sorted=new List<string>(names);
            sorted.Sort(StringComparer.Ordinal);
            return sorted.ToArray();
        }

        internal void AddAndSave(string file,string name)
        {
            if (Contains(name)) return;
            if (!Valid(name) || names.Count>=Limit) throw new IOException("Catalog limit");
            names.Add(name);
            string pending=file+".pending";
            try
            {
                File.WriteAllLines(pending,Names(),new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(pending,file,null);
                else File.Move(pending,file);
            }
            catch
            {
                names.Remove(name);
                throw;
            }
        }
    }
}
