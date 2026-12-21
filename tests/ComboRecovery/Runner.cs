using System;

int[] rewards = { 3, 7, 13, 17, 23, 31, 3, 3, 3 };
int checks = 0;
for (int category = 0; category < rewards.Length; category++)
for (int energy = 0; energy < 32; energy++)
{
    int chain = energy % 4;
    int actual = ComboProbe.Award(chain, energy, category);
    int expected = (rewards[category] + chain) * Math.Min(3, 1 + energy / 10);
    if (actual != expected) throw new Exception($"category={category}, energy={energy}: {actual} != {expected}");
    checks++;
}
foreach (int category in new[] { -1, int.MinValue, int.MaxValue })
    if (ComboProbe.Award(0, 20, category) != 9) throw new Exception("Incorrect default branch");
Console.WriteLine($"{checks} combinations and 3 signed boundary cases passed");
