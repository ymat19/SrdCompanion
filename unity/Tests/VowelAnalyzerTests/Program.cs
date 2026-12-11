// 合成した母音（声門パルス＋フォルマント共振）で VowelAnalyzer の推定を確かめる。実行: dotnet run --project unity/Tests/VowelAnalyzerTests
using System;
using SrdCompanion;
// 声門パルス列 + 2次共振器（フォルマント）で母音を合成し、推定が合うか見る
class P {
  static byte[] Synth(double f0, double[] F, double secs) {
    int sr = 48000, n = (int)(sr*secs);
    double[] x = new double[n];
    var rnd = new Random(1);
    for (int i=0;i<n;i++){ double t=i/(double)sr; double ph=(t*f0*(1+0.02*Math.Sin(2*Math.PI*5*t)))%1.0; x[i]= ph<0.6? Math.Sin(Math.PI*ph/0.6) : 0; x[i]+= 0.02*(rnd.NextDouble()-0.5);} 
    // 微分（声門流→放射）
    for (int i=n-1;i>0;i--) x[i]-=x[i-1];
    double[] bw={80,100,120,150};
    for (int k=0;k<F.Length;k++){ double r=Math.Exp(-Math.PI*bw[k]/sr), th=2*Math.PI*F[k]/sr; double a1=2*r*Math.Cos(th), a2=-r*r, y1=0,y2=0; for(int i=0;i<n;i++){ double y=x[i]+a1*y1+a2*y2; y2=y1;y1=y; x[i]=y;} }
    double mx=0; foreach(var v in x) mx=Math.Max(mx,Math.Abs(v));
    var b=new byte[n*2]; for(int i=0;i<n;i++){ short s=(short)(x[i]/mx*12000); b[2*i]=(byte)s; b[2*i+1]=(byte)(s>>8);} return b;
  }
  static void Main(){
    string[] names={"a","i","u","e","o"};
    double[][] F={ new[]{800,1300,2800.0,3500}, new[]{310,2700,3300.0,3900}, new[]{350,1500,2700.0,3500}, new[]{520,2250,2900.0,3600}, new[]{500,850,2800.0,3500}};
    int ok=0;
    foreach (var f0 in new[]{220.0, 280.0}) for(int v=0;v<5;v++){
      var an=new VowelAnalyzer(); var pcm=Synth(f0,F[v],0.5);
      // チャンクを分けて渡す
      for(int o=0;o<pcm.Length;o+=4800) an.AddPcm16(pcm,o,Math.Min(4800,pcm.Length-o));
      double[] s=new double[5]; double f1=0,f2=0; int c=0;
      for(int k=3;k<an.FrameCount;k++){var fr=an.GetFrame(k); s[0]+=fr.a;s[1]+=fr.i;s[2]+=fr.u;s[3]+=fr.e;s[4]+=fr.o; f1+=fr.f1; f2+=fr.f2; c++;}
      int best=0; for(int q=1;q<5;q++) if(s[q]>s[best]) best=q;
      if(best==v) ok++;
      Console.WriteLine($"f0={f0} {names[v]} -> {names[best]}  F1={f1/c:F0} F2={f2/c:F0}  w=[{string.Join(",", Array.ConvertAll(s,x=>(x/c).ToString("F2")))}] frames={an.FrameCount}");
    }
    var silent=new VowelAnalyzer(); silent.AddPcm16(new byte[48000]); Console.WriteLine($"silent a={silent.GetFrame(5).a} rms={silent.GetFrame(5).rms}");
    Console.WriteLine($"{ok}/10"); if(ok<9) Environment.Exit(1);
  }
}
