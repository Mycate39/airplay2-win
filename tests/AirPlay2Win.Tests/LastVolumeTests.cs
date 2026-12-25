using AirPlay2Win.Core.Config;

namespace AirPlay2Win.Tests;

public class LastVolumeTests
{
    [Fact]
    public void Volume_retrouve_au_lancement_suivant_sans_retenir_muet()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ap2w-{Guid.NewGuid():N}", "last-volume.txt");
        try
        {
            using (var v = new LastVolume(path))
            {
                Assert.Null(v.Load());
                v.Set(-27.427929);
                v.Set(-144); // muet
            }
            using var next = new LastVolume(path);
            Assert.Equal(-27.427929, next.Load());
            File.WriteAllText(path, "abîmé");
            Assert.Null(next.Load());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }
}
