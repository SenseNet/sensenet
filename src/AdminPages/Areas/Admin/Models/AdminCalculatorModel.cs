namespace SenseNet.AdminPages.Areas.Admin.Models;

public sealed record AdminCalculatorModel(int Left, int Right)
{
    public long Sum => (long)Left + Right;
}
