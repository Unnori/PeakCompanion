using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 零外部依赖的 Windows 原生文件选择对话框（comdlg32.dll GetOpenFileNameW）。
    /// 强制启用 OFN_NOCHANGEDIR，防止更改 Unity 进程工作目录。
    /// </summary>
    internal static class NativeFileDialog
    {
        private const int OfnPathMustExist = 0x00000800;
        private const int OfnFileMustExist = 0x00001000;
        private const int OfnNoChangeDir = 0x00000008;
        private const int OfnExplorer = 0x00080000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileName
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public string lpstrFilter;
            public string lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public IntPtr lpstrFileTitle;
            public int nMaxFileTitle;
            public string lpstrInitialDir;
            public string lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public string lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileNameW(ref OpenFileName ofn);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        public static string PickFile(string title, string filter, string initialDir = null)
        {
            const int maxChars = 4096;
            IntPtr fileBuf = IntPtr.Zero;
            try
            {
                fileBuf = Marshal.AllocHGlobal(maxChars * 2);
                Marshal.WriteInt16(fileBuf, 0);

                var ofn = new OpenFileName
                {
                    lStructSize = Marshal.SizeOf(typeof(OpenFileName)),
                    hwndOwner = GetActiveWindow(),
                    lpstrFilter = filter,
                    nFilterIndex = 1,
                    lpstrFile = fileBuf,
                    nMaxFile = maxChars,
                    lpstrInitialDir = !string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir) ? initialDir : null,
                    lpstrTitle = title,
                    Flags = OfnExplorer | OfnPathMustExist | OfnFileMustExist | OfnNoChangeDir
                };

                if (GetOpenFileNameW(ref ofn))
                {
                    string selected = Marshal.PtrToStringUni(fileBuf);
                    return !string.IsNullOrWhiteSpace(selected) && File.Exists(selected) ? selected : null;
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (fileBuf != IntPtr.Zero) Marshal.FreeHGlobal(fileBuf);
            }
            return null;
        }

        public static string PickGlbFile(string initialDir = null, string title = null)
        {
            return PickFile(
                title ?? Loc.T("选择 3D 模型 (.glb)", "Select 3D Model (.glb)"),
                Loc.T(
                    "glTF 2.0 模型 (*.glb)\0*.glb\0所有文件 (*.*)\0*.*\0\0",
                    "glTF 2.0 Model (*.glb)\0*.glb\0All Files (*.*)\0*.*\0\0"),
                initialDir);
        }

        public static string PickPngFile(string title, string initialDir = null)
        {
            return PickFile(
                title ?? Loc.T("选择 2D 立绘 (.png)", "Select 2D Sprite (.png)"),
                Loc.T(
                    "PNG 立绘 (*.png)\0*.png\0所有文件 (*.*)\0*.*\0\0",
                    "PNG Sprite (*.png)\0*.png\0All Files (*.*)\0*.*\0\0"),
                initialDir);
        }

        public static void OpenFolderInExplorer(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }
}
