using Humanizer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.TagHelpers;
using Microsoft.EntityFrameworkCore;
using OLab.Access;
using OLab.Access.Interfaces;
using OLab.Api.Data.Exceptions;
using OLab.Api.Dto;
using OLab.Api.Model;
using OLab.Api.ObjectMapper;
using OLab.Common.Exceptions;
using OLab.Common.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace OLab.Api.Endpoints.Player;

public partial class MapsEndpoint : OLabEndpoint
{
  /// <summary>
  /// Plays specific map node
  /// </summary>
  /// <param name="mapId">map id</param>
  /// <param name="nodeId">node id</param>
  /// <param name="sessionId">session id</param>
  /// <returns>IActionResult</returns>
  public async Task<MapsNodesFullRelationsDto> PlayMapNodeAsync(
    IOLabAuthorization auth,
    uint mapId,
    uint nodeId,
    DynamicScopedObjectsDto body)
  {
    // test if user has access to map.
    if ( !await auth.HasAccessAsync( IOLabAuthorization.AclBitMaskRead, Constants.ScopeLevelMap, mapId ) )
      throw new OLabUnauthorizedException( Constants.ScopeLevelMap, mapId );

    GetLogger().LogInformation( $"{auth.OLabUser.Id}: MapsEndpoint.PlayMapNodeAsync: map {mapId}, node {nodeId}, new play? {body.NewPlay}" );

    // dump out original dynamic objects for logging
    body.Dump( GetLogger(), "Original" );

    // test for valid dynamic objects
    if ( !body.IsValid() )
      throw new OLabUnauthorizedException( "Object validity check failed" );

    var nodeDto = await GetRawNodeAsync( mapId, nodeId, true );

    // now that we had a real node id (because the call may be asking for node '0', which
    // is the map root node), test if user has access to node.
    if ( !await auth.HasAccessAsync(
      IOLabAuthorization.AclBitMaskRead,
      Constants.ScopeLevelNode,
      nodeDto.Id.Value ) )
      throw new OLabUnauthorizedException( Constants.ScopeLevelNode, nodeDto.Id.Value );

    // get all nodes for the map
    var nodesPhys = await _nodesReaderWriter.GetByMapAsync( mapId );

    // filter out any destination links the user does not have access to 
    nodeDto.MapNodeLinks = await ProcessFilteredLinks( auth, body, nodeDto, nodesPhys );

    UpdateNodeCountCounter();

    nodeDto.DynamicObjects = await GetDynamicScopedObjectsTranslatedAsync(
        auth,
        mapId,
        nodeDto.Id.Value );

    // apply any node open counter actions
    await ProcessOnNodeOpenActions( nodeDto.Id.Value, nodeDto.DynamicObjects.Counters );

    // update any server-level counters
    await UpdateServerCounters( body );

    await GetDbContext().SaveChangesAsync();

    ApplyNewSession( auth, mapId, nodeDto.Id.Value, body.NewPlay, nodeDto );
    UpdateNodesVisited( body, nodeDto );

    // ensure list is sorted by name, so that the checksum is consistent across calls
    nodeDto.DynamicObjects.Counters = nodeDto.DynamicObjects.Counters.OrderBy( x => x.Name ).ToList();
    nodeDto.DynamicObjects.RefreshChecksum();

    return nodeDto;
  }

  private static async Task<List<MapNodeLinksDto>> ProcessFilteredLinks(
    IOLabAuthorization auth,
    DynamicScopedObjectsDto body,
    MapsNodesFullRelationsDto nodeDto,
    IList<MapNodes> nodesPhys)
  {
    var filteredLinks = new List<MapNodeLinksDto>();
    foreach ( var mapNodeLink in nodeDto.MapNodeLinks )
    {
      if ( !await auth.HasAccessAsync(
          IOLabAuthorization.AclBitMaskRead,
          Constants.ScopeLevelNode,
          mapNodeLink.DestinationId.Value ) )
        continue;

      // test if the destination node is visit-once
      // AND has been visited previously
      var destinationNodePhys =
        nodesPhys.FirstOrDefault( x => x.Id == mapNodeLink.DestinationId );
      if ( destinationNodePhys.VisitOnce.HasValue && destinationNodePhys.VisitOnce.Value == 1 )
      {
        if ( body.NodesVisited.Contains( destinationNodePhys.Id ) )
          continue;
      }

      filteredLinks.Add( mapNodeLink );
    }

    return filteredLinks;
  }

  private async Task ProcessOnNodeOpenActions(
    uint nodeId,
    List<CountersDto> dtos)
  {
    var newCounters = await ProcessNodeOpenCountersAsync(
      nodeId,
      dtos.Where( x => x.ImageableType == Constants.ScopeLevelMap ).ToList() );

    // update body counter with any that might have just changed
    foreach ( var newCounter in newCounters )
    {
      var targetDto =
        dtos.FirstOrDefault( x => x.Id == newCounter.Id );

      if ( targetDto != null )
      {
        var targetPhys = await GetDbContext().SystemCounters.FirstOrDefaultAsync( x => x.Id == targetDto.Id );
        if ( targetPhys != null )
        {
          targetPhys.Value = Encoding.ASCII.GetBytes( newCounter.Value );
          targetPhys.UpdatedAt = DateTime.UtcNow;
          GetDbContext().SystemCounters.Update( targetPhys );

          targetDto.Value = newCounter.Value;
          targetDto.UpdatedAt = DateTime.UtcNow;
        }
      }
    }
  }

  private async Task UpdateServerCounters(DynamicScopedObjectsDto body)
  {
    var serverCounters
      = body.Counters.Where( x => x.ImageableType == Constants.ScopeLevelServer ).ToList();

    foreach ( var serverCounter in serverCounters )
    {
      GetLogger().LogInformation( $"Updating server-level counter {serverCounter.Name} = {serverCounter.Value}" );

      var phys = await GetDbContext().SystemCounters
        .FirstOrDefaultAsync( x => x.Id == serverCounter.Id );

      phys.Value = Encoding.ASCII.GetBytes( serverCounter.Value );

      GetDbContext().SystemCounters.Update( phys );
    }
  }

  private void UpdateNodesVisited(DynamicScopedObjectsDto body, MapsNodesFullRelationsDto dto)
  {
    // dump out the dynamic objects for logging
    dto.DynamicObjects.Dump( GetLogger(), "New" );

    // initialize/update the nodes visited
    dto.DynamicObjects.NodesVisited = body.NodesVisited;
    if ( !body.NodesVisited.Contains( dto.Id.Value ) )
      dto.DynamicObjects.NodesVisited.Add( dto.Id.Value );
  }

  private void ApplyNewSession(
    IOLabAuthorization auth,
    uint mapId,
    uint nodeId,
    bool newPlay,
    MapsNodesFullRelationsDto dto)
  {
    var session = OLabSession.CreateInstance(
      GetLogger(),
      GetDbContext(),
      auth.AuthenticatedContext );

    session.SetMapId( mapId );

    // if browser signals a new play, then start a new session
    if ( newPlay )
      session.OnStartSession();

    dto.ContextId = session.GetSessionId();
    session.OnPlayNode( dto );

    // extend the session into the new node
    session.OnExtendSessionEnd( nodeId );

    // save current session state to database
    session.SaveSessionState( dto.Id.Value, dto.DynamicObjects );
  }

  /// <summary>
  /// Gets a node, with no security
  /// </summary>
  /// <param name="mapId">Map Id</param>
  /// <param name="nodeId">Node Id</param>
  /// <param name="hideHidden">Flag to hide hidden links</param>
  /// <param name="enableWikiTranslation">Flag to (dis)able wiki tag translation</param>
  /// <returns>MapsNodesFullRelationsDto</returns>
  /// <exception cref="OLabObjectNotFoundException"></exception>
  /// <exception cref="OLabGeneralException"></exception>
  public async Task<MapsNodesFullRelationsDto> GetRawNodeAsync(
    uint mapId,
    uint nodeId,
    bool hideHidden,
    bool enableWikiTranslation = true)
  {
    GetLogger().LogInformation( $"MapsEndpoint.GetRawNodeAsync: map {mapId}, node {nodeId}" );

    MapsNodesFullRelationsDto dto;
    if ( nodeId > 0 )
    {
      dto = await GetNodeAsync( mapId, nodeId, hideHidden, enableWikiTranslation );
      if ( !dto.Id.HasValue )
        throw new OLabObjectNotFoundException( Constants.ScopeLevelNode, nodeId );
    }
    else
    {
      dto = await GetRootNodeAsync( mapId, hideHidden );
      if ( !dto.Id.HasValue )
        throw new OLabGeneralException( $"map {mapId} has no root node" );
    }

    if ( hideHidden )
      dto.MapNodeLinks = dto.MapNodeLinks.Where( x => !x.IsHidden ).ToList();

    return dto;
  }

  /// <summary>
  /// Delete a node from the map
  /// </summary>
  /// <param name="mapId">map id that owns node</param>
  /// <param name="nodeId">node id</param>
  /// <returns>IActionResult</returns>
  public async Task<MapNodesPostResponseDto> DeleteNodeAsync(
    IOLabAuthorization auth,
    uint mapId,
    uint nodeId
  )
  {
    // test if user has access to map.
    if ( !await auth.HasAccessAsync( IOLabAuthorization.AclBitMaskWrite, Constants.ScopeLevelMap, mapId ) )
      throw new OLabUnauthorizedException( Constants.ScopeLevelMap, mapId );

    GetLogger().LogInformation( $"{auth.OLabUser.Id}: MapsEndpoint.DeleteNodeAsync" );

    nodeId = await _mapNodesReader.DeleteNodeAsync( nodeId );

    var responseDto = new MapNodesPostResponseDto
    {
      Id = nodeId
    };

    return responseDto;
  }

  /// <summary>
  /// Updates specific map node
  /// </summary>
  /// <param name="mapId">map id</param>
  /// <param name="nodeId">node id</param>
  /// <param name="dto">node data</param>
  /// <returns>IActionResult</returns>
  public async Task<MapNodesPostResponseDto> PutNodeAsync(
    IOLabAuthorization auth,
    uint mapId,
    uint nodeId,
    [FromBody] MapNodesFullDto dto
  )
  {
    // test if user has access to map.
    if ( !await auth.HasAccessAsync( IOLabAuthorization.AclBitMaskWrite, Constants.ScopeLevelMap, mapId ) )
      throw new OLabUnauthorizedException( Constants.ScopeLevelMap, mapId );

    GetLogger().LogInformation( $"{auth.OLabUser.Id}: MapsEndpoint.PutNodeAsync" );

    var newId = await _mapNodesReader.PutNodeAsync( dto, GetWikiProvider() );

    var responseDto = new MapNodesPostResponseDto
    {
      Id = newId
    };

    return responseDto;

  }

  /// <summary>
  /// ReadAsync node for map
  /// </summary>
  /// <param name="map">Map object</param>
  /// <returns>MapsNodesFullRelationsDto</returns>
  private async Task<MapsNodesFullRelationsDto> GetRootNodeAsync(uint mapId, bool hideHidden)
  {
    GetLogger().LogInformation( $"MapsEndpoint.GetRootNodeAsync. mapId {mapId}" );

    var phys = await _mapNodesReader.GetMapRootNode( mapId, 0 );
    var mapper = new ObjectMapper.MapsNodesFullRelationsMapper(
      GetLogger(),
      GetDbContext(),
      GetWikiProvider() );
    var dto = mapper.PhysicalToDto( phys );

    return dto;
  }

  /// <summary>
  /// 
  /// </summary>
  public void UpdateNodeCountCounter()
  {
    var counter = GetDbContext().SystemCounters.Where( x => x.Name == "nodeCounter" ).FirstOrDefault();

    var value = counter.ValueAsNumber();

    value++;
    counter.ValueFromNumber( value );

    GetDbContext().SystemCounters.Update( counter );
    GetDbContext().SaveChanges();
  }

}
