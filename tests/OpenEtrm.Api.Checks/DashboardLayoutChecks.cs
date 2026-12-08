using System.Text.Json;
using OpenEtrm.Api;
using OpenEtrm.MarketData;

internal static class DashboardLayoutChecks
{
    internal static void Run()
    {
        const string a="00000000-0000-4000-8000-000000000001",b="00000000-0000-4000-8000-000000000002";
        object Widget(string id,string kind,object config)=>new{id,kind,config,board=new{x=0,y=0,w=6,h=5},morning=new{section="prices_positions",order=0}};
        object Group(params string[] tabs)=>new{kind="group",tabs,active=tabs[0]};
        void Valid(object value)=>DashboardLayouts.Validate(JsonSerializer.SerializeToElement(value));
        void Refused(object value){try{Valid(value);}catch(MarketDataException e) when(e.Code=="dashboard_layout"){return;}throw new Exception("Dashboard accepted invalid presentation state.");}
        var widgets=new[]{Widget(a,"trades",new{}),Widget(b,"flows",new{desk="gas"})};
        foreach(var item in new[]{Widget(a,"curve_browser",new{}),Widget(a,"trades",new{}),Widget(a,"flows",new{desk="lng"}),Widget(a,"power_tools",new{items=new[]{"power","physical-power"}}),Widget(a,"system_status",new{topics=new[]{"market","headlines"}})})
            Valid(new{version=1,arrangement="board",widgets=new[]{item}});
        var split=new{kind="split",direction="row",ratio=.65,children=new[]{Group(a),Group(b)}};
        Valid(new{version=1,arrangement="dock",widgets,dock=new{layout=split,collapsed=new[]{b}}});
        Valid(new{version=1,arrangement="board",widgets=new[]{Widget(a,"latest_levels",new{curves=new[]{"synthetic_gas"}})}});
        foreach(var item in new[]{Widget(a,"trades",new{snapshotId=a}),Widget(a,"flows",new{desk="power"}),Widget(a,"power_tools",new{items=new[]{"admin"}}),Widget(a,"system_status",new{topics=new[]{"unknown"}}),Widget(a,"system_status",new{topics=new[]{"market","market"}})})
            Refused(new{version=1,arrangement="board",widgets=new[]{item}});
        Refused(new{version=1,arrangement="dock",widgets,dock=new{layout=Group(a,a),collapsed=Array.Empty<string>()}});
        Refused(new{version=1,arrangement="dock",widgets,dock=new{layout=Group(a,b),collapsed=new[]{"unknown"}}});
        Refused(new{version=1,arrangement="dock",widgets,dock=new{layout=new{kind="split",direction="row",ratio=.99,children=new[]{Group(a),Group(b)}},collapsed=Array.Empty<string>()}});
        Refused(new{version=1,arrangement="board",widgets=new[]{new{id=a,kind="trades",config=new{},board=new{x=10,y=0,w=6,h=5},morning=new{section="prices_positions",order=0}}}});
        var original=JsonSerializer.SerializeToElement(new{version=1,arrangement="dock",widgets,dock=new{layout=split,collapsed=new[]{b}}});
        var replaced=DashboardLayouts.WithWidget(original,JsonSerializer.SerializeToElement(Widget(a,"curve_browser",new{})));
        if(replaced.GetProperty("widgets")[1].GetRawText()!=original.GetProperty("widgets")[1].GetRawText()||replaced.GetProperty("dock").GetRawText()!=original.GetProperty("dock").GetRawText())throw new Exception("Replacing a widget disturbed another widget or its docking.");
        const string third="00000000-0000-4000-8000-0000000000ab";
        var added=DashboardLayouts.WithWidget(original,JsonSerializer.SerializeToElement(Widget(third,"trades",new{})));
        Valid(added);
        if(added.GetProperty("widgets").GetArrayLength()!=3)throw new Exception("The widget was not appended.");
        Refused(new{version=1,arrangement="dock",widgets=new[]{Widget(third,"trades",new{})},dock=new{layout=Group(third.ToUpperInvariant()),collapsed=Array.Empty<string>()}});
        Console.WriteLine("PASS dashboard widget configurations, dock identities, ratios and board bounds");
    }
}
