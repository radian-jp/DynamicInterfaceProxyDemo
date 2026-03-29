using System;

public interface IKitchenGadget
{
    // プロパティ
    string ModelName { get; }

    // イベント
    event EventHandler ProcessCompleted;

    // オーバーロード & ref/out
    void Cook(string food);
    void Cook(int temperature, out bool isSuccess);

    // ジェネリックメソッド
    void Info<T>(ref T data) where T : class;
}

public class SuperOven
{
    public string ModelName => "Oven-Next-2026";
    public event EventHandler? ProcessCompleted;

    public void Cook(string food)
    {
        Console.WriteLine($"[Oven] {food} を調理中...");
        ProcessCompleted?.Invoke(this, EventArgs.Empty);
    }

    public void Cook(int temperature, out bool isSuccess)
    {
        Console.WriteLine($"[Oven] {temperature}度で加熱開始。");
        isSuccess = true;
    }

    public void Info<T>(ref T data) where T : class
    {
        Console.WriteLine($"[Oven] データ型: {typeof(T).Name}, 値: {data}");
        // データを書き換えてみる
        if (data is string) data = (T)(object)"更新された情報";
    }
}

internal class Program
{
    static void Main(string[] args)
    {
        Console.WriteLine("--- InterfaceProxy 全機能テスト ---\n");

        // ターゲット作成
        var oven = new SuperOven();

        // プロキシ作成
        var gadget = InterfaceProxy.Create<IKitchenGadget>(oven);

        // 1. プロパティの読み取り
        Console.WriteLine($"モデル: {gadget.ModelName}");

        // 2. イベントの購読
        gadget.ProcessCompleted += (s, e) => Console.WriteLine(">> 通知: 調理が完了しました！");

        // 3. オーバーロード (String版) とイベント発火
        gadget.Cook("ピザ");

        // 4. オーバーロード (Int版) と out 引数
        bool success;
        gadget.Cook(200, out success);
        Console.WriteLine($"調理成功: {success}");

        // 5. ジェネリックメソッド と ref 引数
        string message = "初期状態";
        gadget.Info(ref message);
        Console.WriteLine($"ref 更新後: {message}");

        Console.WriteLine("\n--- テスト完了 ---");
    }
}