namespace KiriVoice;

internal sealed class AudioNoiseSuppressor
{
    private double _noiseFloor = 180;
    private double _gain = 1.0;

    public void Process(short[] samples, int strength)
    {
        if (samples.Length == 0) return;
        double energy = 0;
        foreach (var sample in samples) energy += (double)sample * sample;
        var rms = Math.Sqrt(energy / samples.Length);

        // Slowly learn the background level only on quiet frames.
        if (rms < Math.Max(700, _noiseFloor * 3.0))
            _noiseFloor = Math.Clamp(_noiseFloor * 0.96 + rms * 0.04, 80, 1800);

        var threshold = Math.Clamp(_noiseFloor * 2.4, 260, 1250);
        var targetGain = rms < threshold ? 1.0 - 0.98 * Math.Clamp(strength, 0, 100) / 100.0 : 1.0;
        var frameGain = targetGain < _gain ? 0.45 : 0.12;

        for (var i = 0; i < samples.Length; i++)
        {
            var magnitude = Math.Abs((int)samples[i]);
            var localGain = magnitude < threshold * 0.65 ? targetGain : 1.0;
            _gain += (localGain - _gain) * frameGain;
            samples[i] = (short)Math.Clamp((int)Math.Round(samples[i] * _gain), short.MinValue, short.MaxValue);
        }
    }
}