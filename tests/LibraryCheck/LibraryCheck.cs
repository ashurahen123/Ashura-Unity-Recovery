using System;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using QRCoder;
using UniRx;
using UnityEditor;
using UnityEngine;

// Copy into Assets/Editor in an isolated validation project with the six runtime libraries.
[InitializeOnLoad]
public static class LibraryCheck
{
    const string Key = "Ashura.LibraryCheck.Active";
    static LibraryCheck() { EditorApplication.playModeStateChanged += State; }
    public static void Run()
    {
        SessionState.SetBool(Key, true);
        EditorApplication.EnterPlaymode();
    }
    static void State(PlayModeStateChange state)
    {
        if (!SessionState.GetBool(Key, false)) return;
        if (state == PlayModeStateChange.EnteredEditMode)
        {
            SessionState.SetBool(Key, false);
            EditorApplication.Exit(SessionState.GetInt(Key + ".result", 1));
        }
        if (state == PlayModeStateChange.EnteredPlayMode)
            EditorApplication.delayCall += Check;
    }
    static void Check()
    {
        int code = 1;
        try
        {
            if (!Application.isPlaying) throw new Exception("Expected Play Mode");
            int sum = 0;
            var subject = new Subject<int>();
            using (subject.Where(x => x > 1).Select(x => x * 3).Subscribe(x => sum += x))
            {
                subject.OnNext(1);
                subject.OnNext(2);
                subject.OnNext(5);
            }
            subject.OnNext(9);
            if (sum != 21) throw new Exception("UniRx subscription");
            var stamp = new Timestamp { Seconds = 12345678912L, Nanos = 999999 };
            if (!stamp.Equals(Timestamp.Parser.ParseFrom(stamp.ToByteArray()))) throw new Exception("Protobuf round trip");
            if (UniTask.FromResult(sum).GetAwaiter().GetResult() != sum) throw new Exception("UniTask result");
            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode("Ashura", QRCodeGenerator.ECCLevel.Q))
            using (var png = new PngByteQRCode(data))
            {
                var bytes = png.GetGraphic(3);
                if (bytes.Length < 24 || bytes[0] != 137 || bytes[1] != 80) throw new Exception("QRCoder PNG");
            }
            float position = 0f;
            var tween = DOTween.To(() => position, v => position = v, 12f, 1f).SetEase(Ease.Linear);
            tween.Goto(0.5f);
            if (Math.Abs(position - 6f) > 0.001f) throw new Exception("DOTween interpolation");
            tween.Kill();
            Debug.Log("ASHURA_LIBRARY_PLAY_PASS");
            code = 0;
        }
        catch (Exception ex) { Debug.LogException(ex); }
        finally
        {
            SessionState.SetInt(Key + ".result", code);
            EditorApplication.ExitPlaymode();
        }
    }
}
