using System;
using System.IO;
using System.Net;

namespace AoE2ReplayDesk
{
    internal static class NativeSmokeTest
    {
        private static int Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            string destination = Path.Combine(Path.GetTempPath(),
                "AoE2ReplayDeskSmoke_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(destination);
            try
            {
                ReplayDownloader downloader = new ReplayDownloader(
                    delegate { return false; },
                    delegate(int percent) { },
                    delegate(string message) { Console.WriteLine(message); });

                InstallResult direct = downloader.Process(new ReplayRequest
                {
                    OriginalUrl = "https://aoe.ms/replay/?gameId=490547917&profileId=251265",
                    Provider = "aoe.ms",
                    MatchId = 490547917,
                    ProfileId = 251265
                }, destination);
                if (direct.Installed.Count != 1)
                    throw new Exception("Direct replay download did not install exactly one file.");

                FileInfo replay = new FileInfo(direct.Installed[0]);
                if (replay.Length != 4266667)
                    throw new Exception("Unexpected replay size: " + replay.Length);

                InstallResult insights = downloader.Process(new ReplayRequest
                {
                    OriginalUrl = "https://www.aoe2insights.com/match/490547917/",
                    Provider = "AoE2Insights",
                    MatchId = 490547917,
                    ProfileId = null
                }, destination);
                if (insights.Installed.Count != 0 || insights.Duplicates.Count != 1)
                    throw new Exception("AoE2Insights replay was not detected as a duplicate.");

                Console.WriteLine("PASS {0} {1}", replay.Name, replay.Length);
                return 0;
            }
            catch (Exception ex)
            {
                string error = ex.GetType().FullName + Environment.NewLine + ex.Message +
                    Environment.NewLine + ex.StackTrace;
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "AoE2ReplayDeskSmoke.error.txt"), error);
                Console.Error.WriteLine(error);
                return 2;
            }
            finally
            {
                try { Directory.Delete(destination, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
