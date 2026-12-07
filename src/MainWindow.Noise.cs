using System;
using System.IO;
using System.Windows;
using NAudio.Wave;
namespace KiriVoice;
public partial class MainWindow
{
    private WaveInEvent? _noiseMeter;
    private static string StrengthPath => NoiseSuppressionFilePath + ".strength";
    private static int LoadNoiseStrength() { try { return Math.Clamp(int.Parse(File.ReadAllText(StrengthPath)),0,100); } catch { return 65; } }
    private void ApplyNoiseSettings()
    {
        if (NoiseStrengthSlider == null || NoiseSuppressionCheck == null) return;
        var strength = (int)NoiseStrengthSlider.Value;
        var enabled = NoiseSuppressionCheck.IsChecked == true;
        if (_webrtc != null) { _webrtc.NoiseStrength = strength; _webrtc.NoiseSuppressionEnabled = enabled; }
        if (_voiceChat != null) { _voiceChat.NoiseStrength = strength; _voiceChat.NoiseSuppressionEnabled = enabled; }
    }
    private void NoiseStrength_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        ApplyNoiseSettings();
        try { Directory.CreateDirectory(Path.GetDirectoryName(StrengthPath)!); File.WriteAllText(StrengthPath, ((int)e.NewValue).ToString()); } catch { }
    }
    private void StartNoiseMeter()
    {
        StopNoiseMeter();
        try {
            _noiseMeter = new WaveInEvent { DeviceNumber = Math.Max(0,_selectedInputDeviceIndex), WaveFormat = new WaveFormat(16000,16,1), BufferMilliseconds = 50 };
            _noiseMeter.DataAvailable += (_,e) => {
                double sum=0; int n=e.BytesRecorded/2;
                if(n==0)return;
                for(int i=0;i<n;i++){double v=BitConverter.ToInt16(e.Buffer,i*2)/32768.0;sum+=v*v;}
                double db=20*Math.Log10(Math.Max(0.0001,Math.Sqrt(sum/n)));
                Dispatcher.BeginInvoke(new Action(()=>MicLevelMeter.Value=Math.Clamp((db+80)*1.25,0,100)));
            };
            _noiseMeter.StartRecording();
        } catch { StopNoiseMeter(); }
    }
    private void StopNoiseMeter(){try{_noiseMeter?.StopRecording();_noiseMeter?.Dispose();}catch{} _noiseMeter=null;}
}