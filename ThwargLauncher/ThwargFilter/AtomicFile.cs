using System;
using System.IO;
using System.Text;

namespace ThwargFilter
{
    // Publish complete files only. The temporary file must be on the same volume.
    public static class AtomicFile
    {
        public static void Write(string path, string contents, bool backup = false)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, contents, new UTF8Encoding(false, true));
                if (File.Exists(path))
                    File.Replace(temporary, path, backup ? path + ".bak" : null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}
