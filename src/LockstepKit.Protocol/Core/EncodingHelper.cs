using System.Text;
using System.IO;

namespace LockstepKit.Protocol
{
    /// <summary>
    /// 인코딩 헬퍼 유틸리티
    ///
    /// 프로젝트 전반에서 UTF-8 인코딩을 일관되게 사용하기 위한 유틸리티
    /// </summary>
    public static class EncodingHelper
    {
        /// <summary>
        /// 프로젝트 표준 인코딩 (UTF-8 with BOM)
        /// </summary>
        public static Encoding UTF8 => new UTF8Encoding(true);

        /// <summary>
        /// UTF-8 without BOM (일부 시스템에서 권장)
        /// </summary>
        public static Encoding UTF8NoBOM => new UTF8Encoding(false);

        /// <summary>
        /// 파일 읽기용 UTF-8 StreamReader 생성
        /// </summary>
        public static StreamReader CreateUTF8Reader(string filePath)
        {
            return new StreamReader(filePath, UTF8, detectEncodingFromByteOrderMarks: true);
        }

        /// <summary>
        /// 파일 쓰기용 UTF-8 StreamWriter 생성
        /// </summary>
        public static StreamWriter CreateUTF8Writer(string filePath, bool append = false)
        {
            return new StreamWriter(filePath, append, UTF8);
        }

        /// <summary>
        /// 문자열을 UTF-8 바이트 배열로 변환
        /// </summary>
        public static byte[] GetUTF8Bytes(string text)
        {
            return UTF8.GetBytes(text);
        }

        /// <summary>
        /// UTF-8 바이트 배열을 문자열로 변환
        /// </summary>
        public static string GetUTF8String(byte[] bytes)
        {
            return UTF8.GetString(bytes);
        }

        /// <summary>
        /// 파일이 UTF-8 인코딩인지 확인
        /// </summary>
        public static bool IsUTF8File(string filePath)
        {
            try
            {
                byte[] buffer = new byte[3];
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read))
                {
                    fs.Read(buffer, 0, 3);
                }

                // UTF-8 BOM 확인: EF BB BF
                if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                {
                    return true;
                }

                // UTF-8 without BOM도 확인 (일부 바이트 패턴으로 판단)
                using (StreamReader reader = new StreamReader(filePath, UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    reader.Peek();
                    return reader.CurrentEncoding.CodePage == UTF8.CodePage;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
