using Rhwp.WinUI;

internal static class DocumentBackupSmoke
{
    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("rhwp-backup-");
        try
        {
            foreach (string extension in new[] { ".hwp", ".hwpx" })
            {
                string file = Path.Combine(directory.FullName, "양식" + extension);
                string backup = Path.ChangeExtension(file, ".bak");
                byte[] first = [1], second = [2, 2], third = [3, 3, 3];
                DocumentFileReceipt original = await DocumentFileStore.PublishAsync(file, first, null, keepPreviousVersion: true);
                Require(!File.Exists(backup));
                DocumentFileReceipt next = await DocumentFileStore.PublishAsync(file, second, original.Fingerprint, keepPreviousVersion: true);
                Require((await File.ReadAllBytesAsync(backup)).SequenceEqual(first));
                var last = await DocumentFileStore.PublishAsync(file, third, next.Fingerprint, keepPreviousVersion: true);
                Require(last.RetainedBackupPath is null && (await File.ReadAllBytesAsync(backup)).SequenceEqual(second));

                await File.WriteAllBytesAsync(file, first);
                try
                {
                    await DocumentFileStore.PublishAsync(file, second, last.Fingerprint, keepPreviousVersion: true);
                    throw new InvalidOperationException("외부 수정 파일을 덮어썼습니다.");
                }
                catch (DocumentFileConflictException) { }
                Require((await File.ReadAllBytesAsync(file)).SequenceEqual(first));
                Require((await File.ReadAllBytesAsync(backup)).SequenceEqual(second));
                await DocumentFileStore.PublishAsync(file, third, original.Fingerprint);
                Require((await File.ReadAllBytesAsync(backup)).SequenceEqual(second));

                File.Delete(backup);
                Directory.CreateDirectory(backup);
                try
                {
                    await DocumentFileStore.PublishAsync(file, first, last.Fingerprint, keepPreviousVersion: true);
                    throw new InvalidOperationException("폴더를 백업으로 사용했습니다.");
                }
                catch (IOException) { }
                Require((await File.ReadAllBytesAsync(file)).SequenceEqual(third));
                Directory.Delete(backup);
                File.Delete(file);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("직전 저장본 백업 검증 실패");
    }
}
