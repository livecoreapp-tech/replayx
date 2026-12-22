using System;
using System.Collections.Generic;

namespace GamingApp.Models;

/// <summary>
/// Uitgesplitste sessiegegevens voor het REPLAYX-matchoverzicht.
/// Alleen aantallen die werkelijk uit clips/events/detectie zijn afgeleid worden gevuld;
/// er worden geen fictieve scores, kills, plaatsingen of wapens verzonnen.
/// </summary>
public sealed class MatchSummary
{
    public string GameName { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public int ClipCount { get; set; }
    public string Result { get; set; } = "MATCH AFGELOPEN";
    public string ResultDetail { get; set; } = "Geen uitkomst gedetecteerd";
    public List<MatchStat> Stats { get; } = new();
}

public sealed class MatchStat
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Value { get; set; }
}
