using System;

// 1. 定義：統合したいインターフェース
public interface ISuperDevice
{
    void TurnOn();  // Lightが担当
    void PlayMusic(); // Radioが担当
    string GetStatus(); // 両方が持っている（衝突が発生する）
}

// 2. 実装：個別の機能を持つクラス群
public class Light
{
    public void TurnOn() => Console.WriteLine("電球が点灯しました。");
    public string GetStatus() => "照明は正常です。";
}

public class Radio
{
    public void PlayMusic() => Console.WriteLine("音楽を再生します：FM 80.2MHz");
    public string GetStatus() => "ラジオは受信良好です。";
}

class Program
{
    static void Main(string[] args)
    {
        Console.WriteLine("=== CompositeInterfaceProxy 実行サンプル ===\n");

        var myLight = new Light();
        var myRadio = new Radio();

        // ---------------------------------------------------------
        // パターンA：重複時にエラーを出す（デフォルト）
        // ---------------------------------------------------------
        try
        {
            Console.WriteLine("パターンA: デフォルト(ErrorOnConflict)で合成を試行...");
            // Light と Radio は両方 GetStatus を持っているため、ここでエラーになる
            var deviceError = CompositeInterfaceProxy.Create<ISuperDevice>(new object[] { myLight, myRadio });
        }
        catch (System.Reflection.AmbiguousMatchException ex)
        {
            Console.WriteLine($"期待通りのエラー: {ex.Message}");
        }

        Console.WriteLine("\n---------------------------------------------------------");

        // ---------------------------------------------------------
        // パターンB：先頭優先（FirstMatch）
        // ---------------------------------------------------------
        Console.WriteLine("パターンB: FirstMatch（Lightを優先）で合成...");
        var lightFirstDevice = CompositeInterfaceProxy.Create<ISuperDevice>(
            new object[] { myLight, myRadio },
            CompositeStrategy.FirstMatch
        );

        lightFirstDevice.TurnOn();     // Lightの実装
        lightFirstDevice.PlayMusic();  // Radioの実装
        Console.WriteLine($"ステータス: {lightFirstDevice.GetStatus()}"); // Light側が呼ばれる

        Console.WriteLine("\n---------------------------------------------------------");

        // ---------------------------------------------------------
        // パターンC：末尾優先（LastMatch）
        // ---------------------------------------------------------
        Console.WriteLine("パターンC: LastMatch（Radioを優先）で合成...");
        var radioFirstDevice = CompositeInterfaceProxy.Create<ISuperDevice>(
            new object[] { myLight, myRadio },
            CompositeStrategy.LastMatch
        );

        radioFirstDevice.TurnOn();
        radioFirstDevice.PlayMusic();
        Console.WriteLine($"ステータス: {radioFirstDevice.GetStatus()}"); // Radio側が呼ばれる

        Console.WriteLine("\n=== 実行完了 ===");
        Console.ReadLine();
    }
}