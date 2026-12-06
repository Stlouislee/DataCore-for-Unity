using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace AroAro.DataCore.Import
{
    /// <summary>
    /// Reads a file the user picked, from wherever the platform actually keeps it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On Android — which includes every standalone headset — a file chosen through the system
    /// picker arrives as a <c>content://</c> URI rather than a path. <see cref="File"/> cannot open
    /// one, so an import path built on <see cref="File.ReadAllText(string)"/> alone works in the
    /// editor and fails silently on the device. This routes such a URI through the Storage Access
    /// Framework and leaves every other platform on the ordinary file APIs.
    /// </para>
    /// <para>
    /// Kept in the package rather than in an application, because the problem belongs to the
    /// platform and not to any one project: a consumer importing a CSV on a headset needs this
    /// whether or not it has ever heard of Aroaro.
    /// </para>
    /// </remarks>
    public static class PlatformFile
    {
        /// <summary>Byte-order mark, which arrives as a character once the bytes are decoded.</summary>
        const char ByteOrderMark = '﻿';

        /// <summary>True when a location is a content URI rather than a file path.</summary>
        public static bool IsContentUri(string location)
            => !string.IsNullOrEmpty(location)
               && location.StartsWith("content://", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reads a picked file as text.
        /// </summary>
        /// <param name="location">A file path, or a <c>content://</c> URI from the system picker.</param>
        /// <param name="text">The file's contents, with any byte-order mark removed.</param>
        /// <param name="error">Why the read failed, when it did.</param>
        /// <returns>False when the file could not be read, in which case <paramref name="error"/> says why.</returns>
        public static bool TryReadAllText(string location, out string text, out string error)
        {
            text = null;
            error = null;

            if (string.IsNullOrWhiteSpace(location))
            {
                error = "No file was selected.";
                return false;
            }

            try
            {
                text = IsContentUri(location) ? ReadContentUri(location) : ReadFile(location);
            }
            catch (Exception ex)
            {
                // Reported rather than logged and swallowed: the caller is a user-facing import
                // that should be able to say what went wrong on the file it was given.
                error = $"Could not read '{DisplayName(location)}': {ex.Message}";
                return false;
            }

            if (string.IsNullOrEmpty(text))
            {
                error = $"'{DisplayName(location)}' is empty.";
                return false;
            }

            return true;
        }

        /// <summary>
        /// A name to show the user for a picked file, whether it came as a path or a URI.
        /// </summary>
        public static string DisplayName(string location)
        {
            if (string.IsNullOrWhiteSpace(location))
            {
                return string.Empty;
            }

            // A content URI's last segment is an opaque document id, but it is what the picker
            // shows and is far better than the whole URI.
            int slash = location.LastIndexOfAny(new[] { '/', '\\' });
            string tail = slash >= 0 && slash < location.Length - 1 ? location.Substring(slash + 1) : location;

            return Uri.UnescapeDataString(tail);
        }

        static string ReadFile(string path)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("File not found.", path);
            }

            // BOM detection so a UTF-8-with-BOM export does not turn the first header into a
            // column named "﻿region" that no encoding will ever match.
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static string ReadContentUri(string uri)
        {
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            using var resolver = activity.Call<AndroidJavaObject>("getContentResolver");
            using var uriClass = new AndroidJavaClass("android.net.Uri");
            using var parsed = uriClass.CallStatic<AndroidJavaObject>("parse", uri);
            using var stream = resolver.Call<AndroidJavaObject>("openInputStream", parsed);

            if (stream == null)
            {
                throw new IOException("The system could not open the selected file.");
            }

            // Every object here is disposed. A JNI local reference that is not released leaks for
            // the lifetime of the frame, and an import loop over a large file makes thousands.
            using var decoder = new AndroidJavaObject("java.io.InputStreamReader", stream, "UTF-8");
            using var reader = new AndroidJavaObject("java.io.BufferedReader", decoder);

            var builder = new StringBuilder(1 << 16);
            string line;
            while ((line = reader.Call<string>("readLine")) != null)
            {
                builder.Append(line).Append('\n');
            }

            reader.Call("close");

            return Strip(builder.ToString());
        }
#else
        static string ReadContentUri(string uri)
        {
            throw new PlatformNotSupportedException(
                "Content URIs are an Android concept; this platform supplies file paths.");
        }
#endif

        static string Strip(string text)
            => !string.IsNullOrEmpty(text) && text[0] == ByteOrderMark ? text.Substring(1) : text;
    }
}
