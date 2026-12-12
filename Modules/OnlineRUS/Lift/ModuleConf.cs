using Shared.Models.Base;
using System;

namespace Lift;

public class ModuleConf : BaseSettings, ICloneable
{
    public ModuleConf(string plugin, string host, bool enable = true, bool streamproxy = false)
    {
        this.enable = enable;
        this.plugin = plugin;
        this.streamproxy = streamproxy;

        if (host != null)
            this.host = host.StartsWith("http") ? host : Decrypt(host);
    }

    /// <summary>Хост плеера zenithjs, отдающего embed со ссылками на поток.</summary>
    public string embedhost { get; set; }

    /// <summary>Идентификатор потребителя в zenithjs (?host=).</summary>
    public string consumerhost { get; set; }

    /// <summary>Referer/Origin для запроса embed.</summary>
    public string embedreferer { get; set; }

    /// <summary>Фронтенды Lift для поиска рабочего api-хоста.</summary>
    public string[] primaryhosts { get; set; }

    /// <summary>Список доменов от sourcecraft (резервный источник).</summary>
    public string sourcecraft { get; set; }

    /// <summary>GitHub Gist со списком доменов (последний резерв).</summary>
    public string gistid { get; set; }

    /// <summary>Подставлять варианты качества из master.m3u8.</summary>
    public bool qualitys { get; set; } = true;

    /// <summary>Предпочитать DASH вместо HLS.</summary>
    public bool dash { get; set; }

    public ModuleConf Clone()
    {
        return (ModuleConf)MemberwiseClone();
    }

    object ICloneable.Clone()
    {
        return MemberwiseClone();
    }
}
