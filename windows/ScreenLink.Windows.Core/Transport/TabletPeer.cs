using System.Net;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 广播模式下的一台平板（对外的只读信息，给界面显示用）。
/// </summary>
public sealed class PeerInfo
{
    /// <summary>
    /// 稳定 id —— 用平板的 IP 地址。
    ///
    /// 用地址而不是名字：名字会重复（两台平板都叫"小米平板"），
    /// 而且用户能改（平板上可以改设备名）。
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>平板的名字（显示用）。</summary>
    public string Name { get; set; } = "";

    /// <summary>平板在局域网里的地址。</summary>
    public string Address { get; set; } = "";

    /// <summary>是否已经连上（正在推流）。</summary>
    public bool Connected { get; set; }

    /// <summary>平板原生分辨率（0 = 还没上报）。</summary>
    public int ScreenWidth { get; set; }

    /// <summary>平板原生分辨率（0 = 还没上报）。</summary>
    public int ScreenHeight { get; set; }
}

/// <summary>
/// 广播模式下的一台"镜像副屏"平板。
///
/// 语义（和产品一起定下来的）：广播时**所有平板显示同一个画面**
/// —— 同一个显示器、同一个 Windows 会话。所以副屏平板只做三件事：
///   1. 接收视频帧；
///   2. 把触摸/按键回传给 Windows（注入同一个桌面）；
///   3. 参与文件传输（可以被指定为发送目标）。
///
/// 它**不参与**会话/显示器选择的决策 —— 那些由主平板决定，
/// 决策结果会同步给所有副屏。
/// </summary>
internal sealed class TabletPeer
{
    public TabletPeer(string id, string name, string address, int port)
    {
        Id = id;
        Name = name;
        Address = address;
        Port = port;
        Link = new LinkSession();
    }

    /// <summary>稳定 id（= 地址）。</summary>
    public string Id { get; }

    /// <summary>平板名字。</summary>
    public string Name { get; set; }

    /// <summary>局域网地址。</summary>
    public string Address { get; }

    /// <summary>平板监听的端口。</summary>
    public int Port { get; set; }

    /// <summary>与这台平板的链路。</summary>
    public LinkSession Link { get; }

    /// <summary>是否已连接（正在推流）。</summary>
    public bool Connected => Link.State == LinkState.Connected && Link.IsAuthenticated;

    /// <summary>
    /// 是否正在发上一帧（1 = 是）。
    ///
    /// 用来做**丢帧保护**：副屏平板网络慢时，如果不管不顾地排队，
    /// 发送队列会越积越多，最后内存爆掉、而且延迟越来越大。
    /// 上一帧还没发完就丢掉这一帧 —— 对副屏来说少几帧没关系，
    /// 拖慢主平板才是灾难。
    /// </summary>
    public int Sending;

    /// <summary>连它的那条任务（用于取消）。</summary>
    public CancellationTokenSource? ConnectCts;

    /// <summary>连接尝试的时间（避免疯狂重试）。</summary>
    public DateTime LastTryAt = DateTime.MinValue;

    /// <summary>转成对外的只读信息。</summary>
    public PeerInfo ToInfo() => new()
    {
        Id = Id,
        Name = Name,
        Address = Address,
        Connected = Connected,
        ScreenWidth = Link.DeviceScreenWidth,
        ScreenHeight = Link.DeviceScreenHeight,
    };
}
