using System;
using System.Collections.Generic;
using System.IO;
using HvrApps.VrPlayer.Playback;

namespace HvrApps.VrPlayer.Media
{
    public readonly struct VrMediaEntry
    {
        public readonly string Name;
        public readonly string FullPath;
        public readonly bool IsDirectory;
        public readonly long FileSizeBytes;
        public readonly VrVideoFormatGuess FormatGuess;
        public readonly bool NeedsExternalCodecHint;

        public VrMediaEntry(
            string name,
            string fullPath,
            bool isDirectory,
            long fileSizeBytes,
            VrVideoFormatGuess formatGuess,
            bool needsExternalCodecHint)
        {
            Name = name;
            FullPath = fullPath;
            IsDirectory = isDirectory;
            FileSizeBytes = fileSizeBytes;
            FormatGuess = formatGuess;
            NeedsExternalCodecHint = needsExternalCodecHint;
        }

        public string FormatSizeText()
        {
            if (IsDirectory)
            {
                return "文件夹";
            }

            double bytes = FileSizeBytes;
            if (bytes >= 1073741824.0)
            {
                return $"{bytes / 1073741824.0:F2} GB";
            }
            if (bytes >= 1048576.0)
            {
                return $"{bytes / 1048576.0:F1} MB";
            }
            if (bytes >= 1024.0)
            {
                return $"{bytes / 1024.0:F0} KB";
            }
            return $"{FileSizeBytes} B";
        }
    }

    /// <summary>
    /// 本地目录扫描与视频过滤服务（支持按文件名自动预判 2D/180°/360° 与 SBS/TB 格式标签）。
    /// </summary>
    public static class VrMediaCatalog
    {
        private static readonly HashSet<string> NativeSupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".m4v", ".mov", ".webm", ".wmv", ".asf", ".avi", ".ogv"
        };

        private static readonly HashSet<string> ExtendedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".ts", ".m2ts", ".flv"
        };

        public static List<VrMediaEntry> ListDirectory(string directoryPath, out string errorMessage)
        {
            errorMessage = string.Empty;
            var entries = new List<VrMediaEntry>(64);

            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            {
                errorMessage = "目录不存在或无法访问";
                return entries;
            }

            try
            {
                string[] subDirs = Directory.GetDirectories(directoryPath);
                Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < subDirs.Length; i++)
                {
                    string dir = subDirs[i];
                    try
                    {
                        var info = new DirectoryInfo(dir);
                        if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        {
                            continue;
                        }

                        entries.Add(new VrMediaEntry(
                            info.Name,
                            info.FullName,
                            true,
                            0L,
                            default,
                            false));
                    }
                    catch
                    {
                        // 忽略无权限目录
                    }
                }

                string[] files = Directory.GetFiles(directoryPath);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < files.Length; i++)
                {
                    string file = files[i];
                    string ext = Path.GetExtension(file);
                    bool isNative = NativeSupportedExtensions.Contains(ext);
                    bool isExtended = !isNative && ExtendedExtensions.Contains(ext);
                    if (!isNative && !isExtended)
                    {
                        continue;
                    }

                    try
                    {
                        var fi = new FileInfo(file);
                        if ((fi.Attributes & FileAttributes.Hidden) != 0)
                        {
                            continue;
                        }

                        VrVideoFormatGuess guess = VrVideoFormatDetector.DetectFromPath(fi.FullName);
                        entries.Add(new VrMediaEntry(
                            fi.Name,
                            fi.FullName,
                            false,
                            fi.Length,
                            guess,
                            isExtended));
                    }
                    catch
                    {
                        // 忽略不可读文件
                    }
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"读取目录失败：{ex.Message}";
            }

            return entries;
        }

        public static string GetParentDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                return null;
            }

            try
            {
                DirectoryInfo parent = Directory.GetParent(directoryPath.TrimEnd('\\', '/'));
                return parent != null ? parent.FullName : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
